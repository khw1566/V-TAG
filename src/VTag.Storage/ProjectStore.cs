using System.Text.Json;
using Microsoft.Data.Sqlite;
using VTag.Timeline;

namespace VTag.Storage;

public sealed partial class ProjectStore
{
    private readonly string connectionString;
    private readonly string workerLockPath;
    private readonly string captureDirectory;
    private readonly long captureByteLimit;

    public ProjectStore(string databasePath, long captureByteLimit = long.MaxValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentOutOfRangeException.ThrowIfNegative(captureByteLimit);
        databasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        workerLockPath = databasePath + ".worker.lock";
        captureDirectory = databasePath + ".captures";
        this.captureByteLimit = captureByteLimit;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, ForeignKeys = true, DefaultTimeout = 5, Pooling = false
        }.ToString();

        using var connection = Open();
        var journal = (string?)Scalar(connection, null, "PRAGMA journal_mode = WAL");
        if (!string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SQLite could not enable WAL.");
        using var transaction = connection.BeginTransaction(deferred: false);
        var version = (long)Scalar(connection, transaction, "PRAGMA user_version")!;
        if (version is < 0 or > SqliteSchema.Version)
            throw new NotSupportedException($"Unsupported project database version: {version}.");
        if (version == 0)
            Execute(connection, transaction, SqliteSchema.Initial);
        if (version < 2)
        {
            Execute(connection, transaction, SqliteSchema.CaptureSlots);
            Execute(connection, transaction, $"PRAGMA user_version = {SqliteSchema.Version}");
        }
        transaction.Commit();
    }

    public void Enqueue(JobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.Options;
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.CameraId);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ClockVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ModelVersion);
        ValidateScore(options.StorageScoreFloor);
        var segments = request.Segments.OrderBy(segment => segment.ProjectRange.Start).ToArray();
        if (request.JobId == Guid.Empty || segments.Length == 0)
            throw new ArgumentException("A job needs an ID and at least one segment.", nameof(request));

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        Execute(connection, transaction, """
            INSERT INTO jobs(id, run_id, camera_id, clock_version, options, priority, state)
            VALUES ($id, $run, $camera, $clock, $options, $priority, 'Queued')
            """, ("$id", Id(request.JobId)), ("$run", options.RunId), ("$camera", options.CameraId),
            ("$clock", options.ClockVersion), ("$options", Json(options)), ("$priority", request.Priority));
        for (var ordinal = 0; ordinal < segments.Length; ordinal++)
        {
            var segment = segments[ordinal];
            var range = segment.ProjectRange;
            if (segment.RecordedRange.Duration != range.Duration ||
                options.RequestedRange.Intersect(range) != range ||
                options.ExcludedRanges.Any(excluded => excluded.Intersect(range) is not null) ||
                (ordinal > 0 && segments[ordinal - 1].ProjectRange.End > range.Start))
                throw new ArgumentException("Invalid, excluded, or overlapping analysis segment.", nameof(request));
            Execute(connection, transaction, """
                INSERT INTO segments(job_id, ordinal, run_id, media_id, recorded_start_ticks,
                                     project_start_ticks, project_end_ticks, input)
                VALUES ($id, $ordinal, $run, $media, $recorded, $start, $end, $input)
                """, ("$id", Id(request.JobId)), ("$ordinal", ordinal), ("$run", options.RunId),
                ("$media", segment.Stream.MediaId), ("$recorded", segment.RecordedRange.Start.UtcTicks),
                ("$start", range.Start.UtcTicks), ("$end", range.End.UtcTicks), ("$input", Json(segment)));
        }
        transaction.Commit();
    }

    public bool SetPriority(Guid jobId, int priority) => ChangeJob(jobId, """
        UPDATE jobs SET priority = $priority WHERE id = $id
        AND state IN ('Queued', 'Running', 'Paused', 'WaitingForInput')
        """, ("$priority", priority));

    public bool Pause(Guid jobId) => ChangeJob(jobId, """
        UPDATE jobs SET pause_requested = CASE WHEN state = 'Running' THEN 1 ELSE 0 END,
                        state = CASE WHEN state = 'Running' THEN state ELSE 'Paused' END
        WHERE id = $id AND state IN ('Queued', 'Running', 'WaitingForInput')
        """);

    public bool Resume(Guid jobId) => ChangeJob(jobId, """
        UPDATE jobs SET pause_requested = 0, reason = NULL,
                        state = CASE WHEN state = 'Running' THEN state ELSE 'Queued' END
        WHERE id = $id AND (state IN ('Paused', 'WaitingForInput') OR pause_requested = 1)
        """);

    private bool ChangeJob(Guid jobId, string sql, params (string, object?)[] parameters)
    {
        using var connection = Open();
        return Execute(connection, null, sql, [("$id", Id(jobId)), .. parameters]) == 1;
    }

    internal FileStream AcquireWorker()
    {
        var workerLock = new FileStream(workerLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            ReconcileCaptures();
            RecoverInterruptedWork();
            return workerLock;
        }
        catch
        {
            workerLock.Dispose();
            throw;
        }
    }

    private void RecoverInterruptedWork()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        Execute(connection, transaction, """
            UPDATE segments SET state = 'Pending', claim = NULL WHERE state = 'Running';
            UPDATE jobs SET state = CASE pause_requested WHEN 1 THEN 'Paused' ELSE 'Queued' END,
                            pause_requested = 0 WHERE state = 'Running';
            """);
        transaction.Commit();
    }

    internal SegmentClaim? ClaimNext()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        SegmentWork work;
        using (var command = Command(connection, transaction, """
            SELECT j.id, s.ordinal, j.options, s.input, s.failures, previous.tracking,
                CASE WHEN previous.ordinal IS NULL THEN (
                    SELECT earlier.tracking FROM segments earlier
                    WHERE earlier.job_id = s.job_id AND earlier.ordinal < s.ordinal AND earlier.state = 'Completed'
                    ORDER BY earlier.ordinal DESC LIMIT 1
                ) END
            FROM jobs j
            JOIN segments s ON s.job_id = j.id AND s.ordinal = (
                SELECT MIN(ordinal) FROM segments WHERE job_id = j.id AND state = 'Pending')
            LEFT JOIN segments previous ON previous.job_id = s.job_id AND previous.ordinal = s.ordinal - 1
                AND previous.state = 'Completed' AND previous.project_end_ticks = s.project_start_ticks
            WHERE j.state = 'Queued'
            ORDER BY j.priority DESC, j.sequence
            LIMIT 1
            """))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read())
                return null;
            ReadOnlyMemory<byte>? checkpoint = null;
            if (!reader.IsDBNull(5))
                checkpoint = new ReadOnlyMemory<byte>((byte[])reader.GetValue(5));
            work = new SegmentWork(Guid.Parse(reader.GetString(0)), reader.GetInt32(1),
                Parse<RunOptions>(reader.GetString(2)), Parse<SegmentInput>(reader.GetString(3)),
                reader.GetInt32(4), checkpoint)
            {
                TrackingStateBeforeGap = reader.IsDBNull(6) ? (ReadOnlyMemory<byte>?)null
                    : new ReadOnlyMemory<byte>((byte[])reader.GetValue(6))
            };
        }
        var token = Guid.NewGuid().ToString("N");
        Execute(connection, transaction, """
            UPDATE segments SET state = 'Running', claim = $claim WHERE job_id = $id AND ordinal = $ordinal;
            UPDATE jobs SET state = 'Running', reason = NULL WHERE id = $id;
            """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal), ("$claim", token));
        transaction.Commit();
        return new SegmentClaim(work, token);
    }

    internal bool Commit(SegmentClaim claim, SegmentOutput output, Action? beforeCommit = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!OwnsClaim(connection, transaction, claim))
            return false;
        var work = claim.Work;
        using var insert = Command(connection, transaction, """
            INSERT INTO results(job_id, ordinal, result_key, kind, project_ticks, score, object_class,
                                event_kind, direction, review, payload)
            VALUES ($id, $ordinal, $key, $kind, $time, $score, $class, $event, $direction, $review, $payload)
            """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal), ("$key", ""), ("$kind", ""),
            ("$time", 0L), ("$score", 0D), ("$class", ""), ("$event", null), ("$direction", null),
            ("$review", ""), ("$payload", ""));
        insert.Prepare();
        long? continuousStart = null;
        foreach (var result in output.Results)
        {
            ValidateScore(result.Score);
            if (result.Kind == ResultKind.Detection && result.Score < work.Options.StorageScoreFloor)
                continue;
            if (!work.Input.ProjectRange.Contains(result.ProjectTime))
            {
                if (result.Kind != ResultKind.Event || result.ProjectTime >= work.Input.ProjectRange.Start)
                    throw new ArgumentException("The result must belong to its segment's project time.", nameof(output));
                long eventTicks = result.ProjectTime.UtcTicks;
                if (continuousStart is null || eventTicks < continuousStart.Value)
                    continuousStart = FindContinuousStart(connection, transaction, work, eventTicks);
                if (eventTicks < continuousStart.Value)
                    throw new ArgumentException("A delayed event must belong to the same continuous analysis range.", nameof(output));
            }
            ArgumentException.ThrowIfNullOrWhiteSpace(result.Key);
            insert.Parameters["$key"].Value = result.Key;
            insert.Parameters["$kind"].Value = result.Kind.ToString();
            insert.Parameters["$time"].Value = result.ProjectTime.UtcTicks;
            insert.Parameters["$score"].Value = result.Score;
            insert.Parameters["$class"].Value = result.ObjectClass;
            insert.Parameters["$event"].Value = (object?)result.EventKind ?? DBNull.Value;
            insert.Parameters["$direction"].Value = (object?)result.Direction ?? DBNull.Value;
            insert.Parameters["$review"].Value = result.Review.ToString();
            insert.Parameters["$payload"].Value = Json(result);
            insert.ExecuteNonQuery();
        }
        var replacedFiles = StoreCaptures(connection, transaction, work, output.Captures);
        Execute(connection, transaction, """
            UPDATE segments SET state = 'Completed', tracking = $tracking, claim = NULL, reason = NULL
            WHERE job_id = $id AND ordinal = $ordinal;
            UPDATE jobs SET checkpoint_ticks = $checkpoint WHERE id = $id;
            """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal), ("$tracking", output.TrackingState.ToArray()),
            ("$checkpoint", work.Input.ProjectRange.End.UtcTicks));
        SetJobAfterSegment(connection, transaction, work.JobId);
        beforeCommit?.Invoke();
        transaction.Commit();
        foreach (var name in replacedFiles)
            TryDeleteCaptureFile(name);
        return true;
    }

    private static long FindContinuousStart(SqliteConnection connection, SqliteTransaction transaction, SegmentWork work,
        long eventTicks) =>
        (long)Scalar(connection, transaction, """
            WITH RECURSIVE continuous(ordinal, start_ticks) AS (
                VALUES ($ordinal, $start)
                UNION ALL
                SELECT s.ordinal, s.project_start_ticks
                FROM continuous c
                JOIN segments s ON s.job_id = $id AND s.ordinal = c.ordinal - 1
                WHERE c.start_ticks > $event AND s.state = 'Completed' AND s.project_end_ticks = c.start_ticks
                    AND s.tracking IS NOT NULL
            )
            SELECT MIN(start_ticks) FROM continuous
            """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal),
            ("$start", work.Input.ProjectRange.Start.UtcTicks), ("$event", eventTicks))!;

    internal void Release(SegmentClaim claim, SegmentFailure failure, string? reason)
    {
        if (failure == SegmentFailure.Pause)
            ReconcileCaptures();

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (!OwnsClaim(connection, transaction, claim))
            return;
        var work = claim.Work;
        Execute(connection, transaction, """
            UPDATE segments SET state = $state, claim = NULL, reason = $reason, failures = failures + $increment
            WHERE job_id = $id AND ordinal = $ordinal
            """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal), ("$reason", reason),
            ("$state", failure is SegmentFailure.Skip or SegmentFailure.FailJob ? "Failed" : "Pending"),
            ("$increment", (failure is SegmentFailure.Retry or SegmentFailure.Skip) && reason is not null ? 1 : 0));
        SetJobAfterSegment(connection, transaction, work.JobId, failure, reason);
        transaction.Commit();
    }

    private static void SetJobAfterSegment(SqliteConnection connection, SqliteTransaction transaction, Guid jobId,
        SegmentFailure? failure = null, string? reason = null)
    {
        Execute(connection, transaction, """
            UPDATE jobs SET state = CASE
                WHEN $failure = 'FailJob' THEN 'Failed'
                WHEN NOT EXISTS (SELECT 1 FROM segments WHERE job_id = $id AND state = 'Pending') THEN
                    CASE WHEN NOT EXISTS (SELECT 1 FROM segments WHERE job_id = $id AND state = 'Failed')
                         THEN 'Completed'
                         WHEN EXISTS (SELECT 1 FROM segments WHERE job_id = $id AND state = 'Completed')
                         THEN 'CompletedWithGaps' ELSE 'Failed' END
                WHEN pause_requested = 1 OR $failure = 'Pause' THEN 'Paused'
                WHEN $failure = 'WaitForInput' THEN 'WaitingForInput'
                ELSE 'Queued' END,
                pause_requested = 0, reason = $reason
            WHERE id = $id
            """, ("$id", Id(jobId)), ("$failure", failure?.ToString()), ("$reason", reason));
    }

    private static bool OwnsClaim(SqliteConnection connection, SqliteTransaction transaction, SegmentClaim claim) =>
        Scalar(connection, transaction, """
            SELECT 1 FROM segments WHERE job_id = $id AND ordinal = $ordinal AND state = 'Running' AND claim = $claim
            """, ("$id", Id(claim.Work.JobId)), ("$ordinal", claim.Work.Ordinal), ("$claim", claim.Token)) is not null;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA synchronous = FULL");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string, object?)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string, object?)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string, object?)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar();
    }

    private static string Id(Guid id) => id.ToString("N");
    private static DateTimeOffset Time(long ticks) => new(ticks, TimeSpan.Zero);
    private static string Json<T>(T value) => JsonSerializer.Serialize(value);
    private static T Parse<T>(string json) => JsonSerializer.Deserialize<T>(json)
        ?? throw new InvalidDataException($"Missing {typeof(T).Name} in the project database.");

    private static void ValidateScore(double score)
    {
        if (!double.IsFinite(score) || score < 0 || score > 1)
            throw new ArgumentOutOfRangeException(nameof(score));
    }
}
