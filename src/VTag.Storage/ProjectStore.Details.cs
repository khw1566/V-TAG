using Microsoft.Data.Sqlite;

namespace VTag.Storage;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DetailMode>))]
public enum DetailMode { OnSearch, Immediate }
public enum DetailColor { Red, Orange, Yellow, Green, Blue, Purple, White, Gray, Black }
public enum DetailVehicle { Bicycle, Car, Motorcycle, Bus, Truck }
public sealed record DetailAttribute<T>(T Value, double Confidence, string CaptureKey) where T : struct, Enum;
public sealed record DetailResult(DetailAttribute<DetailVehicle>? Vehicle, DetailAttribute<DetailColor>? Color,
    string? RepresentativeKey, bool HasCapture, string ModelVersion);
public sealed record DetailReview(DetailVehicle? Vehicle, DetailColor? Color, bool Confirmed = false);
public sealed record DetailEntry(string TrackId, bool Queued, DetailResult? Result, DetailReview? Review,
    CaptureReference? Capture, string? Error = null)
{
    public bool Paused { get; init; }
}
internal sealed record DetailWork(Guid JobId, string TrackId, RunOptions Options, int Priority);

public sealed partial class ProjectStore
{
    public const string DetailVersion = "crop-yolo-body-v1";
    private static bool HasDetailErrorColumn(SqliteConnection connection, SqliteTransaction? transaction = null) =>
        (long)Scalar(connection, transaction, "SELECT COUNT(*) FROM pragma_table_info('detail_work') WHERE name = 'error'")! != 0;

    private const string QueueSql = """
        INSERT OR IGNORE INTO detail_work(job_id, track_id, version)
        SELECT r.job_id, json_extract(r.payload, '$.TrackId'), $version
        FROM results r
        JOIN jobs j ON j.id = r.job_id
        JOIN segments s ON s.job_id = r.job_id AND s.ordinal = r.ordinal AND s.state = 'Completed'
        WHERE r.job_id = $id AND r.kind = 'Appearance' AND json_extract(r.payload, '$.TrackId') IS NOT NULL
            AND
        """;

    private static void QueueImmediateDetails(SqliteConnection connection, SqliteTransaction transaction, SegmentWork work)
    {
        if (work.Options.DetailMode != DetailMode.Immediate)
            return;
        Execute(connection, transaction, QueueSql + """
             j.state IN ('Completed', 'CompletedWithGaps') AND lower(r.object_class) <> 'person'
            """, ("$id", Id(work.JobId)), ("$version", DetailVersion));
    }

    public void QueueDetails(Guid jobId, IEnumerable<string> trackIds)
    {
        var tracks = trackIds.Distinct(StringComparer.Ordinal).ToArray();
        if (tracks.Length == 0)
            return;
        using var connection = Open();
        Execute(connection, null, QueueSql + """
             json_extract(r.payload, '$.TrackId') IN (SELECT value FROM json_each($tracks))
            """, ("$id", Id(jobId)), ("$version", DetailVersion), ("$tracks", Json(tracks)));
    }

    public void RetryDetails(Guid jobId, IEnumerable<string> trackIds)
    {
        using var connection = Open();
        Execute(connection, null, """
            UPDATE detail_work SET error = NULL WHERE job_id = $id AND version = $version AND error IS NOT NULL
                AND track_id IN (SELECT value FROM json_each($tracks))
            """, ("$id", Id(jobId)), ("$version", DetailVersion), ("$tracks", Json(trackIds.Distinct().ToArray())));
    }

    public IReadOnlyDictionary<string, DetailEntry> GetDetails(Guid jobId, IEnumerable<string> trackIds)
    {
        using var connection = Open();
        long version = (long)Scalar(connection, null, "PRAGMA user_version")!;
        bool supported = version >= 4;
        var detail = supported ? """
            LEFT JOIN detail_work d ON d.job_id = $id AND d.track_id = t.value AND d.version = $version
            LEFT JOIN detail_reviews r ON r.job_id = $id AND r.track_id = t.value
            """ : "";
        string fields = supported ? "d.track_id, d.result, r.review" : "NULL, NULL, NULL";
        string preferred = supported ? "json_extract(d.result, '$.RepresentativeKey')" : "NULL";
        string failure = (version >= 5 || supported && HasDetailErrorColumn(connection)) ? "d.error" : "NULL";
        string paused = version >= 5 ? "(SELECT detail_paused = 1 OR state = 'Paused' OR pause_requested = 1 FROM jobs WHERE id = $id)" :
            "(SELECT state = 'Paused' OR pause_requested = 1 FROM jobs WHERE id = $id)";
        using var command = Command(connection, null, $"""
            SELECT t.value, {fields}, c.payload, c.file_name, {failure}, COALESCE({paused}, 0) FROM json_each($tracks) t
            {detail}
            LEFT JOIN captures c ON c.job_id = $id AND c.track_id = t.value AND c.capture_key = COALESCE(
                {preferred}, (SELECT a.capture_key FROM captures a WHERE a.job_id = $id AND a.track_id = t.value
                    ORDER BY a.file_name IS NULL, a.capture_key, a.ordinal LIMIT 1))
            """, ("$id", Id(jobId)), ("$version", DetailVersion), ("$tracks", Json(trackIds.Distinct().ToArray())));
        using var reader = command.ExecuteReader();
        var results = new Dictionary<string, DetailEntry>(StringComparer.Ordinal);
        while (reader.Read())
        {
            string track = reader.GetString(0);
            var capture = reader.IsDBNull(4) ? null : Parse<CaptureReference>(reader.GetString(4));
            if (capture is not null && !reader.IsDBNull(5))
            {
                var path = Path.Combine(captureDirectory, reader.GetString(5));
                if (File.Exists(path))
                    capture = capture with { Path = path };
            }
            results[track] = new DetailEntry(track, !reader.IsDBNull(1) && reader.IsDBNull(2) && reader.IsDBNull(6),
                reader.IsDBNull(2) ? null : Parse<DetailResult>(reader.GetString(2)),
                reader.IsDBNull(3) ? null : Parse<DetailReview>(reader.GetString(3)), capture,
                reader.IsDBNull(6) ? null : reader.GetString(6)) { Paused = reader.GetBoolean(7) };
        }
        return results;
    }

    public void SetDetailReview(Guid jobId, string trackId, DetailReview? review)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        if ((review?.Vehicle is { } vehicle && !Enum.IsDefined(vehicle)) ||
            (review?.Color is { } color && !Enum.IsDefined(color)) ||
            review is { Confirmed: true } && (review.Vehicle is null || review.Color is null))
            throw new ArgumentException("Invalid detail review.", nameof(review));
        using var connection = Open();
        if (review is null or { Vehicle: null, Color: null })
            Execute(connection, null, "DELETE FROM detail_reviews WHERE job_id = $id AND track_id = $track",
                ("$id", Id(jobId)), ("$track", trackId));
        else if (Execute(connection, null, """
                INSERT INTO detail_reviews(job_id, track_id, review)
                SELECT $id, $track, $review WHERE EXISTS (
                    SELECT 1 FROM results WHERE job_id = $id AND kind = 'Appearance'
                    AND json_extract(payload, '$.TrackId') = $track
                )
                ON CONFLICT(job_id,track_id) DO UPDATE SET review = excluded.review
                """, ("$id", Id(jobId)), ("$track", trackId), ("$review", Json(review))) != 1)
            throw new ArgumentException("No appearance exists for the selected track.", nameof(trackId));
    }

    internal DetailWork? NextDetail()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT d.job_id, d.track_id, j.options, j.priority FROM detail_work d JOIN jobs j ON j.id = d.job_id
            WHERE d.version = $version AND d.result IS NULL AND d.error IS NULL
                AND j.state <> 'Paused' AND j.pause_requested = 0 AND j.detail_paused = 0
            ORDER BY j.priority DESC, j.sequence, d.rowid LIMIT 1
            """, ("$version", DetailVersion));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new DetailWork(Guid.Parse(reader.GetString(0)), reader.GetString(1),
            Parse<RunOptions>(reader.GetString(2)), reader.GetInt32(3)) : null;
    }

    internal bool CompleteDetail(DetailWork work, DetailResult? result, string? error = null)
    {
        using var connection = Open();
        return Execute(connection, null, """
            UPDATE detail_work SET result = $result, error = $error
            WHERE job_id = $id AND track_id = $track AND version = $version AND result IS NULL AND error IS NULL
            """, ("$id", Id(work.JobId)), ("$track", work.TrackId), ("$version", DetailVersion),
            ("$result", result is null ? null : Json(result)), ("$error", error)) == 1;
    }
}
