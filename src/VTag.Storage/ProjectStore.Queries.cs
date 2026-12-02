using VTag.Timeline;

namespace VTag.Storage;

public sealed partial class ProjectStore
{
    public IReadOnlyList<JobProgress> GetJobs()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT j.id, j.options, j.priority, j.state, j.pause_requested,
                SUM(CASE WHEN s.state = 'Completed' THEN 1 ELSE 0 END), COUNT(*),
                SUM(CASE WHEN s.state = 'Completed' THEN s.project_end_ticks - s.project_start_ticks ELSE 0 END),
                SUM(s.project_end_ticks - s.project_start_ticks), j.checkpoint_ticks, j.reason
            FROM jobs j JOIN segments s ON s.job_id = j.id
            GROUP BY j.id ORDER BY j.priority DESC, j.sequence
            """);
        using var reader = command.ExecuteReader();
        var jobs = new List<JobProgress>();
        while (reader.Read())
        {
            jobs.Add(new JobProgress(Guid.Parse(reader.GetString(0)), Parse<RunOptions>(reader.GetString(1)),
                reader.GetInt32(2), Enum.Parse<JobState>(reader.GetString(3)), reader.GetBoolean(4),
                reader.GetInt32(5), reader.GetInt32(6), TimeSpan.FromTicks(reader.GetInt64(7)),
                TimeSpan.FromTicks(reader.GetInt64(8)), reader.IsDBNull(9) ? null : Time(reader.GetInt64(9)),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return jobs;
    }

    public IReadOnlyList<SegmentProgress> GetSegments(Guid jobId)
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
