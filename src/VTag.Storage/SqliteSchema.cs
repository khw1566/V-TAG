namespace VTag.Storage;

internal static class SqliteSchema
{
    internal const int Version = 6;
    // Disposal record for captured images: when, which recorded-time cutoff, how many files and bytes.
    internal const string CapturePurges = """
        CREATE TABLE IF NOT EXISTS capture_purges (
            sequence INTEGER PRIMARY KEY,
            purged_ticks INTEGER NOT NULL,
            cutoff_ticks INTEGER,
            reason TEXT NOT NULL,
            file_count INTEGER NOT NULL,
            byte_count INTEGER NOT NULL
        );
        """;
    internal const string DetailScheduling = """
        ALTER TABLE jobs ADD COLUMN detail_paused INTEGER NOT NULL DEFAULT 0;
        UPDATE jobs SET detail_paused = 1 WHERE state = 'Paused' OR pause_requested = 1;
        DROP INDEX IF EXISTS detail_pending;
        CREATE INDEX detail_pending ON detail_work(job_id, version) WHERE result IS NULL AND error IS NULL;
        """;
    internal const string Details = """
        CREATE TABLE detail_work (
            job_id TEXT NOT NULL REFERENCES jobs(id),
            track_id TEXT NOT NULL,
            version TEXT NOT NULL,
            result TEXT,
            error TEXT,
            PRIMARY KEY(job_id, track_id, version)
        );
        CREATE INDEX detail_pending ON detail_work(job_id, version) WHERE result IS NULL AND error IS NULL;
        CREATE TABLE detail_reviews (
            job_id TEXT NOT NULL REFERENCES jobs(id),
            track_id TEXT NOT NULL,
            review TEXT NOT NULL,
            PRIMARY KEY(job_id, track_id)
        );
        """;
    internal const string SegmentDevice = "ALTER TABLE segments ADD COLUMN inference_device TEXT;";
    internal const string Initial = """
        CREATE TABLE jobs (
            sequence INTEGER PRIMARY KEY,
            id TEXT NOT NULL UNIQUE,
            run_id TEXT NOT NULL,
            camera_id TEXT NOT NULL,
            clock_version TEXT NOT NULL,
            options TEXT NOT NULL,
            priority INTEGER NOT NULL,
            state TEXT NOT NULL,
            pause_requested INTEGER NOT NULL DEFAULT 0,
            reason TEXT,
            checkpoint_ticks INTEGER,
            UNIQUE(run_id, camera_id)
        );
        CREATE INDEX jobs_queue ON jobs(state, priority DESC, sequence);

        CREATE TABLE segments (
            job_id TEXT NOT NULL REFERENCES jobs(id),
            ordinal INTEGER NOT NULL,
            run_id TEXT NOT NULL,
            media_id TEXT NOT NULL,
            recorded_start_ticks INTEGER NOT NULL,
            project_start_ticks INTEGER NOT NULL,
            project_end_ticks INTEGER NOT NULL CHECK(project_end_ticks > project_start_ticks),
            input TEXT NOT NULL,
            state TEXT NOT NULL DEFAULT 'Pending',
            claim TEXT,
            failures INTEGER NOT NULL DEFAULT 0,
            tracking BLOB,
            reason TEXT,
            PRIMARY KEY(job_id, ordinal),
            UNIQUE(run_id, media_id, recorded_start_ticks)
        );
        CREATE INDEX segments_queue ON segments(job_id, state, ordinal);

        CREATE TABLE results (
            job_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            result_key TEXT NOT NULL,
            kind TEXT NOT NULL,
            project_ticks INTEGER NOT NULL,
            score REAL NOT NULL CHECK(score BETWEEN 0 AND 1),
            object_class TEXT NOT NULL,
            event_kind TEXT,
            direction TEXT,
            review TEXT NOT NULL,
            payload TEXT NOT NULL,
            PRIMARY KEY(job_id, ordinal, result_key),
            FOREIGN KEY(job_id, ordinal) REFERENCES segments(job_id, ordinal)
        );
        CREATE INDEX results_query ON results(kind, project_ticks, score);

        CREATE TABLE captures (
            job_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            capture_key TEXT NOT NULL,
            track_id TEXT NOT NULL,
            file_name TEXT UNIQUE,
            byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
            payload TEXT NOT NULL,
            PRIMARY KEY(job_id, ordinal, capture_key),
            FOREIGN KEY(job_id, ordinal) REFERENCES segments(job_id, ordinal)
        );
        CREATE INDEX captures_track ON captures(job_id, track_id, ordinal);
        """;

    internal const string CaptureSlots = """
        CREATE TABLE capture_slots (
            job_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL,
            capture_key TEXT NOT NULL,
            track_id TEXT NOT NULL,
            file_name TEXT UNIQUE,
            byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
            payload TEXT NOT NULL,
            PRIMARY KEY(job_id, track_id, capture_key),
            FOREIGN KEY(job_id, ordinal) REFERENCES segments(job_id, ordinal)
        );
        INSERT INTO capture_slots(job_id, ordinal, capture_key, track_id, file_name, byte_length, payload)
        SELECT job_id, ordinal, capture_key, track_id, file_name, byte_length, payload
        FROM (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY job_id, track_id, capture_key
                    ORDER BY (file_name IS NOT NULL) DESC, ordinal DESC
                ) AS slot_rank
                FROM captures
        )
        WHERE slot_rank = 1;
        DROP TABLE captures;
        ALTER TABLE capture_slots RENAME TO captures;
        CREATE INDEX captures_track ON captures(job_id, track_id, ordinal);
        """;
}
