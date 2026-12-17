using Microsoft.Data.Sqlite;

namespace VTag.Storage;

/// <summary>Saved capture images, counted by the recorded time of the segment they came from.</summary>
public sealed record CaptureUsage(int Files, long Bytes, DateTimeOffset? Oldest);

public sealed record CapturePurgeResult(int Files, long Bytes);

public sealed record CapturePurgeRecord(DateTimeOffset PurgedAt, DateTimeOffset? Cutoff, string Reason, int Files, long Bytes);

public sealed partial class ProjectStore
{
    /// <summary>Saved capture files, optionally only those recorded before <paramref name="recordedBefore"/>.</summary>
    public CaptureUsage GetCaptureUsage(DateTimeOffset? recordedBefore = null)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT COUNT(*), COALESCE(SUM(c.byte_length), 0), MIN(s.project_start_ticks) FROM captures c
            JOIN segments s ON s.job_id = c.job_id AND s.ordinal = c.ordinal
            WHERE c.file_name IS NOT NULL AND ($cutoff IS NULL OR s.project_end_ticks <= $cutoff)
            """, ("$cutoff", recordedBefore?.UtcTicks));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new CaptureUsage(reader.GetInt32(0), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero));
    }

    /// <summary>
    /// Deletes capture image files whose segment was recorded before <paramref name="recordedBefore"/>, or all of them
    /// when it is null. Detection results and the original video stay; the capture rows keep their boxes and frame
    /// references, so a capture can be recreated from the source video. Each purge is recorded in capture_purges.
    /// </summary>
    public CapturePurgeResult PurgeCaptures(DateTimeOffset? recordedBefore, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var files = new List<string>();
        long bytes = 0;
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            var cutoff = recordedBefore?.UtcTicks;
            using (var select = Command(connection, transaction, """
                SELECT c.file_name, c.byte_length FROM captures c
                JOIN segments s ON s.job_id = c.job_id AND s.ordinal = c.ordinal
                WHERE c.file_name IS NOT NULL AND ($cutoff IS NULL OR s.project_end_ticks <= $cutoff)
                """, ("$cutoff", cutoff)))
            using (var reader = select.ExecuteReader())
            {
                while (reader.Read())
                {
                    files.Add(reader.GetString(0));
                    bytes += reader.GetInt64(1);
                }
            }
            if (files.Count > 0)
            {
                Execute(connection, transaction, """
                    UPDATE captures SET file_name = NULL, byte_length = 0
                    WHERE file_name IS NOT NULL AND ($cutoff IS NULL OR EXISTS (
                        SELECT 1 FROM segments s WHERE s.job_id = captures.job_id AND s.ordinal = captures.ordinal
                            AND s.project_end_ticks <= $cutoff))
                    """, ("$cutoff", cutoff));
            }
            Execute(connection, transaction, """
                INSERT INTO capture_purges(purged_ticks, cutoff_ticks, reason, file_count, byte_count)
                VALUES ($now, $cutoff, $reason, $files, $bytes)
                """, ("$now", DateTimeOffset.UtcNow.UtcTicks), ("$cutoff", cutoff), ("$reason", reason),
                ("$files", files.Count), ("$bytes", bytes));
            transaction.Commit();
        }
        // Files go after the commit; one still open elsewhere is reclaimed when a worker next opens the project.
        foreach (var name in files)
            TryDeleteCaptureFile(name);
        return new CapturePurgeResult(files.Count, bytes);
    }

    public IReadOnlyList<CapturePurgeRecord> GetCapturePurges(int limit = 20)
    {
        using var connection = Open();
        if ((long)Scalar(connection, null, "PRAGMA user_version")! < 6)
            return [];
        using var command = Command(connection, null, """
            SELECT purged_ticks, cutoff_ticks, reason, file_count, byte_count FROM capture_purges
            ORDER BY sequence DESC LIMIT $limit
            """, ("$limit", limit));
        using var reader = command.ExecuteReader();
        var records = new List<CapturePurgeRecord>();
        while (reader.Read())
            records.Add(new CapturePurgeRecord(new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero),
                reader.IsDBNull(1) ? null : new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero),
                reader.GetString(2), reader.GetInt32(3), reader.GetInt64(4)));
        return records;
    }
}
