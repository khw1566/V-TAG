using Microsoft.Data.Sqlite;

namespace VTag.Storage;

public sealed partial class ProjectStore
{
    private List<string> StoreCaptures(SqliteConnection connection, SqliteTransaction transaction, SegmentWork work,
        IReadOnlyList<CaptureDraft> captures)
    {
        var replacedFiles = new List<string>();
        if (captures.Count == 0)
            return replacedFiles;

        var bytesUsed = (long)Scalar(connection, transaction, "SELECT COALESCE(SUM(byte_length), 0) FROM captures")!;
        foreach (var slot in captures.GroupBy(capture => (capture.TrackId, capture.Key)))
        {
            // The analyzer emits replacements in observation order.
            var capture = slot.Last();
            ArgumentException.ThrowIfNullOrWhiteSpace(capture.Key);
            ArgumentException.ThrowIfNullOrWhiteSpace(capture.TrackId);
            string? previousName = null;
            long previousLength = 0;
            using (var lookup = Command(connection, transaction, """
                SELECT file_name, byte_length FROM captures
                WHERE job_id = $id AND track_id = $track AND capture_key = $key
                """, ("$id", Id(work.JobId)), ("$track", capture.TrackId), ("$key", capture.Key)))
            using (var reader = lookup.ExecuteReader())
            {
                if (reader.Read() && !reader.IsDBNull(0))
                {
                    previousName = reader.GetString(0);
                    previousLength = reader.GetInt64(1);
                }
            }

            var savedCount = (long)Scalar(connection, transaction, """
                SELECT COUNT(*) FROM captures WHERE job_id = $id AND track_id = $track AND file_name IS NOT NULL
                """, ("$id", Id(work.JobId)), ("$track", capture.TrackId))!;
            string? fileName = null;
            var length = 0;
            var otherBytes = bytesUsed - previousLength;
            if ((previousName is not null || savedCount < 3) && !capture.Png.IsEmpty &&
                capture.Png.Length <= captureByteLimit - otherBytes)
            {
                fileName = PublishCapture(capture.Png);
                length = capture.Png.Length;
                bytesUsed = otherBytes + length;
                if (previousName is not null)
                    replacedFiles.Add(previousName);
            }
            else if (previousName is not null)
                continue;

            var reference = new CaptureReference(capture.Key, capture.TrackId, capture.Frame, capture.Box, null);
            Execute(connection, transaction, """
                INSERT INTO captures(job_id, ordinal, capture_key, track_id, file_name, byte_length, payload)
                VALUES ($id, $ordinal, $key, $track, $file, $bytes, $payload)
                ON CONFLICT(job_id, track_id, capture_key) DO UPDATE SET
                    ordinal = excluded.ordinal, file_name = excluded.file_name,
                    byte_length = excluded.byte_length, payload = excluded.payload
                """, ("$id", Id(work.JobId)), ("$ordinal", work.Ordinal), ("$key", capture.Key),
                ("$track", capture.TrackId), ("$file", fileName), ("$bytes", length), ("$payload", Json(reference)));
            Execute(connection, transaction, """
                UPDATE detail_work SET result = NULL, error = NULL
                WHERE job_id = $id AND track_id = $track AND (result IS NOT NULL OR error IS NOT NULL)
                """, ("$id", Id(work.JobId)), ("$track", capture.TrackId));
        }

        return replacedFiles;
    }

    private void TryDeleteCaptureFile(string name)
    {
        var suffix = name.EndsWith(".png.tmp", StringComparison.Ordinal) ? 8 : 4;
        if (name.Length != 5 + 32 + suffix || !name.StartsWith("vtag-", StringComparison.Ordinal)
            || (suffix == 4 && !name.EndsWith(".png", StringComparison.Ordinal))
            || !Guid.TryParseExact(name.AsSpan(5, 32), "N", out _))
            return;

        try
        {
            File.Delete(Path.Combine(captureDirectory, name));
        }
        catch (IOException)
        {
            // A subsequent worker can reclaim files still in use.
        }
        catch (UnauthorizedAccessException)
        {
            // Cleanup is retried when the worker next opens the project.
        }
    }

    private string PublishCapture(ReadOnlyMemory<byte> png)
    {
        Directory.CreateDirectory(captureDirectory);
        var name = "vtag-" + Guid.NewGuid().ToString("N") + ".png";
        var finalPath = Path.Combine(captureDirectory, name);
        var temporary = finalPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(png.Span);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, finalPath);
        return name;
    }

    private void ReconcileCaptures(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!Directory.Exists(captureDirectory))
            return;
        using var command = Command(connection, transaction, "SELECT file_name FROM captures WHERE file_name IS NOT NULL");
        using var reader = command.ExecuteReader();
        var committed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            committed.Add(reader.GetString(0));

        foreach (var path in Directory.EnumerateFiles(captureDirectory))
        {
            var name = Path.GetFileName(path);
            if (!committed.Contains(name))
                TryDeleteCaptureFile(name);
        }
    }
}
