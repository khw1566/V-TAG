using VTag.Timeline;
using Microsoft.Data.Sqlite;

namespace VTag.Storage;

public sealed partial class ProjectStore
{
    public IReadOnlyDictionary<InferenceDevice, long> GetDeviceCompletedTicks()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT inference_device, SUM(project_end_ticks - project_start_ticks)
            FROM segments WHERE state = 'Completed' AND inference_device IS NOT NULL GROUP BY inference_device
            """);
        using var reader = command.ExecuteReader();
        var devices = new Dictionary<InferenceDevice, long>();
        while (reader.Read())
            devices[Parse<InferenceDevice>(reader.GetString(0))] = reader.GetInt64(1);
        return devices;
    }

    public IReadOnlyList<JobProgress> GetJobs()
    {
        using var connection = Open();
        long version = (long)Scalar(connection, null, "PRAGMA user_version")!;
        string detailPaused = version >= 5 ? "j.detail_paused" : "0";
        string detailCount = version >= 4 ? """
            (SELECT COUNT(*) FROM detail_work d WHERE d.job_id = j.id AND d.version = $detail_version AND d.result IS NULL)
            """ : "0";
        using var command = Command(connection, null, $"""
            SELECT j.id, j.options, j.priority, j.state, j.pause_requested,
                SUM(CASE WHEN s.state = 'Completed' THEN 1 ELSE 0 END), COUNT(*),
                SUM(CASE WHEN s.state = 'Completed' THEN s.project_end_ticks - s.project_start_ticks ELSE 0 END),
                SUM(s.project_end_ticks - s.project_start_ticks), j.checkpoint_ticks, j.reason, {detailPaused}, {detailCount}
            FROM jobs j JOIN segments s ON s.job_id = j.id
            GROUP BY j.id ORDER BY j.priority DESC, j.sequence
            """, ("$detail_version", DetailVersion));
        using var reader = command.ExecuteReader();
        var jobs = new List<JobProgress>();
        while (reader.Read())
        {
            jobs.Add(new JobProgress(Guid.Parse(reader.GetString(0)), Parse<RunOptions>(reader.GetString(1)),
                reader.GetInt32(2), Enum.Parse<JobState>(reader.GetString(3)), reader.GetBoolean(4),
                reader.GetInt32(5), reader.GetInt32(6), TimeSpan.FromTicks(reader.GetInt64(7)),
                TimeSpan.FromTicks(reader.GetInt64(8)), reader.IsDBNull(9) ? null : Time(reader.GetInt64(9)),
                reader.IsDBNull(10) ? null : reader.GetString(10))
            {
                DetailPaused = reader.GetBoolean(11), PendingDetails = reader.GetInt32(12)
            });
        }
        return jobs;
    }

    public IReadOnlyList<SegmentProgress> GetSegments(Guid jobId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT input, state, reason, inference_device FROM segments WHERE job_id = $id ORDER BY ordinal
            """, ("$id", Id(jobId)));
        using var reader = command.ExecuteReader();
        var segments = new List<SegmentProgress>();
        while (reader.Read())
            segments.Add(new SegmentProgress(Parse<SegmentInput>(reader.GetString(0)),
                Enum.Parse<SegmentState>(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetString(2))
            {
                Device = reader.IsDBNull(3) ? null : Parse<InferenceDevice>(reader.GetString(3))
            });
        return segments;
    }

    public IEnumerable<StoredResult> ReadResults(ResultFilter filter)
    {
        ValidateScore(filter.MinimumScore);
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT r.job_id, r.ordinal, j.options, r.payload
            FROM results r JOIN jobs j ON j.id = r.job_id
            JOIN segments s ON s.job_id = r.job_id AND s.ordinal = r.ordinal
            WHERE s.state = 'Completed' AND r.kind = $kind
                AND r.project_ticks >= $start AND r.project_ticks < $end AND r.score >= $score
                AND ($camera IS NULL OR j.camera_id = $camera)
                AND ($clock IS NULL OR j.clock_version = $clock)
                AND ($run IS NULL OR j.run_id = $run)
                AND ($class IS NULL OR r.object_class = $class)
                AND ($event IS NULL OR r.event_kind = $event)
                AND ($direction IS NULL OR r.direction = $direction)
                AND ($review IS NULL OR r.review = $review)
            ORDER BY r.project_ticks, j.sequence, r.ordinal, r.result_key
            """, ("$kind", filter.Kind.ToString()), ("$start", filter.Range.Start.UtcTicks),
            ("$end", filter.Range.End.UtcTicks), ("$score", filter.MinimumScore), ("$camera", filter.CameraId),
            ("$clock", filter.ClockVersion), ("$run", filter.RunId), ("$class", filter.ObjectClass),
            ("$event", filter.EventKind), ("$direction", filter.Direction), ("$review", filter.Review?.ToString()));
        foreach (var row in ReadStoredResults(command))
            yield return row;
    }

    public IEnumerable<StoredResult> ReadDetectionCandidates(Guid jobId, TimeRange range)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            WITH observations AS (
                SELECT r.ordinal, r.payload, r.project_ticks, r.result_key,
                    ROW_NUMBER() OVER (
                        PARTITION BY r.ordinal, json_extract(r.payload, '$.TrackId'), r.object_class
                        ORDER BY r.score DESC, r.project_ticks, r.result_key
                    ) AS rank
                FROM results r
                JOIN segments s ON s.job_id = r.job_id AND s.ordinal = r.ordinal
                WHERE r.job_id = $id AND s.state = 'Completed' AND r.kind = 'Detection'
                    AND r.project_ticks >= $start AND r.project_ticks < $end AND r.score >= 0.30
                    AND json_extract(r.payload, '$.TrackId') IS NOT NULL
            )
            SELECT j.id, o.ordinal, j.options, o.payload
            FROM observations o JOIN jobs j ON j.id = $id
            WHERE o.rank = 1
            ORDER BY o.project_ticks, o.ordinal, o.result_key
            """, ("$id", Id(jobId)), ("$start", range.Start.UtcTicks), ("$end", range.End.UtcTicks));
        foreach (var row in ReadStoredResults(command))
            yield return row;
    }

    private static IEnumerable<StoredResult> ReadStoredResults(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        RunOptions? options = null;
        var previousJob = Guid.Empty;
        while (reader.Read())
        {
            var job = Guid.Parse(reader.GetString(0));
            if (job != previousJob)
            {
                options = Parse<RunOptions>(reader.GetString(2));
                previousJob = job;
            }
            yield return new StoredResult(job, reader.GetInt32(1), options!, Parse<AnalysisResult>(reader.GetString(3)));
        }
    }

    public IReadOnlyList<CaptureReference> GetCaptures(Guid jobId, string trackId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT c.file_name, c.payload FROM captures c
            JOIN segments s ON s.job_id = c.job_id AND s.ordinal = c.ordinal
            WHERE c.job_id = $id AND c.track_id = $track AND s.state = 'Completed'
            ORDER BY c.ordinal, c.capture_key
            """, ("$id", Id(jobId)), ("$track", trackId));
        using var reader = command.ExecuteReader();
        var captures = new List<CaptureReference>();
        while (reader.Read())
        {
            var capture = Parse<CaptureReference>(reader.GetString(1));
            if (!reader.IsDBNull(0))
            {
                var path = Path.Combine(captureDirectory, reader.GetString(0));
                if (File.Exists(path))
                    capture = capture with { Path = path };
            }
            captures.Add(capture);
        }
        return captures;
    }
}
