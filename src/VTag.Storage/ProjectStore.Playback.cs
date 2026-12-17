using Microsoft.Data.Sqlite;

namespace VTag.Storage;

public sealed partial class ProjectStore
{
    /// <summary>Opens existing results for a playback client without creating or migrating the database.</summary>
    public static ProjectStore OpenReadOnly(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        return new ProjectStore(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadOnly,
            ForeignKeys = true, DefaultTimeout = 5, Pooling = false
        });
    }

    private ProjectStore(SqliteConnectionStringBuilder options)
    {
        connectionString = options.ToString();
        DatabasePath = options.DataSource;
        workerLockPath = options.DataSource + ".worker.lock";
        captureDirectory = options.DataSource + ".captures";
    }

    public InferenceDevice? GetLastInferenceDevice(Guid jobId)
    {
        using var connection = Open();
        if ((long)Scalar(connection, null, "PRAGMA user_version")! < 3)
            return null;
        var json = Scalar(connection, null, """
            SELECT inference_device FROM segments
            WHERE job_id = $id AND state = 'Completed' AND inference_device IS NOT NULL
            ORDER BY ordinal DESC LIMIT 1
            """, ("$id", Id(jobId))) as string;
        return json is null ? null : Parse<InferenceDevice>(json);
    }

    /// <summary>Reads source intervals and states from both existing CPU databases and newer databases.</summary>
    public IReadOnlyList<SegmentProgress> GetPlaybackSegments(Guid jobId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT input, state, reason FROM segments WHERE job_id = $id ORDER BY ordinal
            """, ("$id", Id(jobId)));
        using var reader = command.ExecuteReader();
        var segments = new List<SegmentProgress>();
        while (reader.Read())
            segments.Add(new SegmentProgress(Parse<SegmentInput>(reader.GetString(0)),
                Enum.Parse<SegmentState>(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return segments;
    }
}
