using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexTaskManager.Core;

public sealed class Store
{
    private readonly string connectionString;
    public StatePaths Paths { get; }

    public Store(StatePaths paths)
    {
        Paths = paths;
        connectionString = new SqliteConnectionStringBuilder { DataSource = paths.Database, DefaultTimeout = 10 }.ToString();
        using var db = Open();
        Exec(db, "PRAGMA journal_mode=WAL;");
        using var tx = db.BeginTransaction();
        Exec(db, """
            CREATE TABLE IF NOT EXISTS system_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS jobs (
                id TEXT PRIMARY KEY, config TEXT NOT NULL, scheduler_state TEXT NOT NULL, scheduler_hash TEXT,
                scheduler_error TEXT, thread_id TEXT, created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS runs (
                id TEXT PRIMARY KEY, job_id TEXT NOT NULL, job_name TEXT NOT NULL, source TEXT NOT NULL,
                slot_epoch INTEGER, fire_key TEXT, run_key TEXT NOT NULL UNIQUE, status TEXT NOT NULL,
                started_at INTEGER NOT NULL, finished_at INTEGER, thread_id TEXT, turn_id TEXT, error TEXT,
                parent_run_id TEXT, late INTEGER NOT NULL, tokens INTEGER, duration_ms INTEGER,
                prompt_sha256 TEXT NOT NULL, fingerprint TEXT NOT NULL, worker_pid INTEGER NOT NULL,
                worker_started_at INTEGER NOT NULL, worker_exe TEXT NOT NULL, cancel_requested INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS run_schedule_slot ON runs(job_id,source,slot_epoch);
            CREATE UNIQUE INDEX IF NOT EXISTS run_quota_fire ON runs(job_id,fire_key) WHERE fire_key IS NOT NULL;
            CREATE INDEX IF NOT EXISTS run_started ON runs(started_at DESC);
            CREATE INDEX IF NOT EXISTS run_job_status ON runs(job_id,status);
            CREATE UNIQUE INDEX IF NOT EXISTS run_retry_parent ON runs(parent_run_id) WHERE parent_run_id IS NOT NULL;
            CREATE TABLE IF NOT EXISTS trigger_state (job_id TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS gates (job_id TEXT NOT NULL, slot_epoch INTEGER NOT NULL,
                deadline INTEGER NOT NULL, revision TEXT NOT NULL, PRIMARY KEY(job_id,slot_epoch));
            CREATE TABLE IF NOT EXISTS quota_fires (job_id TEXT NOT NULL, fire_key TEXT NOT NULL,
                state TEXT NOT NULL, created_at INTEGER NOT NULL, run_id TEXT, PRIMARY KEY(job_id,fire_key));
            CREATE TABLE IF NOT EXISTS attempts (failed_turn_id TEXT PRIMARY KEY, client_message_id TEXT NOT NULL UNIQUE,
                run_id TEXT NOT NULL, fingerprint TEXT NOT NULL, state TEXT NOT NULL, created_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY, time INTEGER NOT NULL, category TEXT NOT NULL, detail TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS scheduler_sync_log (id INTEGER PRIMARY KEY, time INTEGER NOT NULL,
                status TEXT NOT NULL, detail TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS quota_history (time INTEGER PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS run_tombstones (run_key TEXT PRIMARY KEY);
            INSERT OR IGNORE INTO system_meta VALUES('schema_version','1');
            """, tx);
        if (!Equals(Scalar(db, "SELECT value FROM system_meta WHERE key='schema_version'", tx), "1"))
            throw new InvalidDataException("不支持此状态数据库版本。");
        tx.Commit();
    }

    private SqliteConnection Open()
    {
        StatePaths.RejectLinks(Paths.Database);
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static SqliteCommand Cmd(SqliteConnection db, string sql, SqliteTransaction? tx, params object?[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue($"$p{i}", args[i] ?? DBNull.Value);
        return cmd;
    }

    private static int Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null, params object?[] args)
    {
        using var cmd = Cmd(db, sql, tx, args);
        return cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? tx = null, params object?[] args)
    {
        using var cmd = Cmd(db, sql, tx, args);
        return cmd.ExecuteScalar();
    }

    private int Write(string sql, params object?[] args)
    {
        using var db = Open();
        return Exec(db, sql, null, args);
    }

    private T[] Read<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var db = Open();
        using var cmd = Cmd(db, sql, null, args);
        using var reader = cmd.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows.ToArray();
    }

    private static string? Text(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetString(i);
    private static long? Number(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetInt64(i);
    private static JobRow ReadJob(SqliteDataReader r) => new(Wire.Decode<Job>(r.GetString(0)), r.GetString(1),
        Text(r, 2), Text(r, 3), Text(r, 4), r.GetInt64(5));
    private const string JobSelect = "SELECT config,scheduler_state,scheduler_hash,scheduler_error,thread_id,updated_at FROM jobs";
    public JobRow[] Jobs() => Read(JobSelect + " ORDER BY updated_at DESC,id", ReadJob);
    public JobRow? Job(string id) => Read(JobSelect + " WHERE id=$p0", ReadJob, Wire.Id(id)).SingleOrDefault();

    public void SaveJob(Job job)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var prior = Scalar(db, "SELECT config FROM jobs WHERE id=$p0", tx, job.Id) as string;
        var old = prior is null ? null : Wire.Decode<Job>(prior);
        Exec(db, """
            INSERT INTO jobs VALUES($p0,$p1,'pending',NULL,NULL,NULL,$p2,$p2)
            ON CONFLICT(id) DO UPDATE SET config=$p1,scheduler_state='pending',scheduler_error=NULL,updated_at=$p2
            """, tx, job.Id, Wire.Encode(job), Wire.Now);
        if (old is null || old.Enabled != job.Enabled || Wire.Encode(old.Quota) != Wire.Encode(job.Quota)
            || old.TriggerMode != job.TriggerMode)
            Exec(db, "DELETE FROM trigger_state WHERE job_id=$p0", tx, job.Id);
        if (old is not null && (!job.Enabled || old.Revision != job.Revision))
            Exec(db, "DELETE FROM gates WHERE job_id=$p0", tx, job.Id);
        if (old is not null && (!string.Equals(old.Cwd, job.Cwd, StringComparison.OrdinalIgnoreCase)
            || old.Sandbox != job.Sandbox || old.ApprovalPolicy != job.ApprovalPolicy || old.ThreadPolicy != job.ThreadPolicy))
            Exec(db, "UPDATE jobs SET thread_id=NULL WHERE id=$p0", tx, job.Id);
        tx.Commit();
        Paths.WakeAgent();
    }

    public void DeleteJob(string id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Exec(db, "DELETE FROM gates WHERE job_id=$p0; DELETE FROM trigger_state WHERE job_id=$p0; DELETE FROM jobs WHERE id=$p0",
            tx, Wire.Id(id));
        tx.Commit();
        Paths.WakeAgent();
    }
    public void SchedulerState(string id, string state, string? hash = null, string? error = null) =>
        Write("UPDATE jobs SET scheduler_state=$p1,scheduler_hash=$p2,scheduler_error=$p3 WHERE id=$p0", id, state, hash, error);
    public void SetThread(string id, string threadId) => Write("UPDATE jobs SET thread_id=$p1 WHERE id=$p0", id, threadId);

    private const string RunSelect = """
        SELECT id,job_id,job_name,source,slot_epoch,fire_key,run_key,status,started_at,finished_at,
            thread_id,turn_id,error,parent_run_id,late,tokens,duration_ms,prompt_sha256,cancel_requested FROM runs
        """;
    private static Run ReadRun(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        Number(r, 4), Text(r, 5), r.GetString(6), r.GetString(7), r.GetInt64(8), Number(r, 9), Text(r, 10), Text(r, 11),
        Text(r, 12), Text(r, 13), r.GetBoolean(14), Number(r, 15), Number(r, 16), r.GetString(17), r.GetBoolean(18));
    public Run[] Runs(int limit = 200, string? jobId = null) => Read(RunSelect
        + " WHERE ($p1 IS NULL OR job_id=$p1) ORDER BY started_at DESC,rowid DESC LIMIT $p0",
        ReadRun, Math.Clamp(limit, 1, 1000), jobId);
    public Run? Run(string id) => Read(RunSelect + " WHERE id=$p0", ReadRun, Wire.Id(id)).SingleOrDefault();
    public Run? FindRun(string key) => Read(RunSelect + " WHERE run_key=$p0", ReadRun, key).SingleOrDefault();
    public string? ActiveRun(string jobId) => Read("""
        SELECT id FROM runs WHERE job_id=$p0 AND status IN ('starting','running','waiting_quota') LIMIT 1
        """, r => r.GetString(0), jobId).SingleOrDefault();
    public bool HasUncertain(string jobId) => Read("SELECT 1 FROM runs WHERE job_id=$p0 AND status='uncertain' LIMIT 1",
        r => r.GetInt32(0), jobId).Length != 0;

    public bool InsertRun(Job job, string id, string source, long? slot, string? fire, string key, string status,
        bool late, string? parent, string? reason = null)
    {
        using var process = Process.GetCurrentProcess();
        var now = Wire.Now;
        return Write("""
            INSERT INTO runs(id,job_id,job_name,source,slot_epoch,fire_key,run_key,status,started_at,finished_at,error,
                parent_run_id,late,duration_ms,prompt_sha256,fingerprint,worker_pid,worker_started_at,worker_exe)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13,$p14,$p15,$p16,$p17,$p18)
            ON CONFLICT DO NOTHING
            """, id, job.Id, job.Name, source, slot, fire, key, status, now, status == "starting" ? null : now,
            reason, parent, late, status == "starting" ? null : 0, Wire.Hash(job.Prompt), Wire.Hash(Wire.Encode(job)),
            process.Id, process.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath) == 1;
    }
    public void Progress(string id, string status, string? threadId, string? turnId) =>
        Write("UPDATE runs SET status=$p1,thread_id=$p2,turn_id=$p3 WHERE id=$p0 AND finished_at IS NULL",
            id, status, threadId, turnId);
    public void Finish(string id, string status, string? error, long? tokens, long durationMs) =>
        Write("UPDATE runs SET status=$p1,error=$p2,tokens=$p3,finished_at=$p4,duration_ms=$p5 WHERE id=$p0 AND finished_at IS NULL",
            id, status, error, tokens, Wire.Now, durationMs);
    public bool Cancel(string id) => Write("""
        UPDATE runs SET cancel_requested=1 WHERE id=$p0 AND status IN ('starting','running','waiting_quota')
        """, Wire.Id(id)) == 1;
    public bool IsCancelled(string id) => Read("SELECT cancel_requested FROM runs WHERE id=$p0",
        r => r.GetBoolean(0), id).SingleOrDefault();
    public bool RecordAttempt(string id, string turn, string message, string fingerprint) => Write("""
        INSERT INTO attempts VALUES($p0,$p1,$p2,$p3,'attempted',$p4) ON CONFLICT DO NOTHING
        """, turn, message, id, fingerprint, Wire.Now) == 1;
    public void AttemptState(string message, string state) =>
        Write("UPDATE attempts SET state=$p1 WHERE client_message_id=$p0", message, state);

    // The exclusive job lease is the liveness authority. Recovery never terminates a PID from the database.
    public void RecoverJob(string id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Exec(db, """
            UPDATE attempts SET state='uncertain' WHERE state='attempted' AND run_id IN
                (SELECT id FROM runs WHERE job_id=$p0 AND finished_at IS NULL);
            """, tx, id);
        Exec(db, """
            UPDATE runs SET status='uncertain',error='worker_lost',finished_at=$p1,
                duration_ms=MAX(0,($p1-started_at)*1000) WHERE job_id=$p0 AND finished_at IS NULL;
            """, tx, id, Wire.Now);
        tx.Commit();
    }
    public void Recover()
    {
        foreach (var id in Read("SELECT DISTINCT job_id FROM runs WHERE finished_at IS NULL", r => r.GetString(0)))
        {
            using var lease = Paths.TryLock("job-" + id);
            if (lease is not null) RecoverJob(id);
        }
    }

    public Trigger Trigger(string id) => Read("SELECT value FROM trigger_state WHERE job_id=$p0",
        r => Wire.Decode<Trigger>(r.GetString(0)), id).SingleOrDefault()
        ?? new Trigger(id, EnabledAt: Job(id)?.UpdatedAt ?? Wire.Now);
    public Trigger[] Triggers() => Read("SELECT value FROM trigger_state", r => Wire.Decode<Trigger>(r.GetString(0)));
    public void SaveTrigger(Trigger value) =>
        Write("INSERT INTO trigger_state VALUES($p0,$p1) ON CONFLICT(job_id) DO UPDATE SET value=$p1",
            value.JobId, Wire.Encode(value));
    public Gate[] Gates() => Read("SELECT job_id,slot_epoch,deadline,revision FROM gates ORDER BY slot_epoch",
        r => new Gate(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3)));
    public bool AddGate(Gate gate) => Write("INSERT OR IGNORE INTO gates VALUES($p0,$p1,$p2,$p3)",
        gate.JobId, gate.SlotEpoch, gate.Deadline, gate.Revision) == 1;
    public void RemoveGate(string id, long slot) => Write("DELETE FROM gates WHERE job_id=$p0 AND slot_epoch=$p1", id, slot);
    public bool Claim(string jobId, string key) => Write("""
        INSERT INTO quota_fires VALUES($p0,$p1,'claimed',$p2,NULL)
        ON CONFLICT(job_id,fire_key) DO UPDATE SET state='claimed',created_at=$p2 WHERE state='failed_prelaunch'
        """, jobId, key, Wire.Now) == 1;
    public string? FireState(string jobId, string key) => Read("SELECT state FROM quota_fires WHERE job_id=$p0 AND fire_key=$p1",
        r => r.GetString(0), jobId, key).SingleOrDefault();
    public void MarkFire(string jobId, string key, string state, string? runId = null) => Write("""
        UPDATE quota_fires SET state=$p2,run_id=COALESCE($p3,run_id) WHERE job_id=$p0 AND fire_key=$p1
            AND state IN ('claimed','launched')
        """, jobId, key, state, runId);
    public void RecoverFires()
    {
        Write("""
            UPDATE quota_fires AS fire SET state=COALESCE((
                SELECT CASE WHEN run.status='uncertain' THEN 'uncertain' ELSE 'completed' END
                FROM runs AS run WHERE run.job_id=fire.job_id AND run.fire_key=fire.fire_key AND run.finished_at IS NOT NULL
            ),'uncertain') WHERE fire.state IN ('claimed','launched') AND fire.created_at < $p0
                AND NOT EXISTS (SELECT 1 FROM runs AS run WHERE run.job_id=fire.job_id AND run.fire_key=fire.fire_key
                    AND run.finished_at IS NULL)
            """, Wire.Now - 180);
    }

    public Settings Settings() => Read("SELECT value FROM settings WHERE key='app'",
        r => Wire.Decode<Settings>(r.GetString(0))).SingleOrDefault() ?? new Settings();
    public void SaveSettings(Settings value)
    {
        if (value.Theme is not ("system" or "light" or "dark") || value.RetentionDays is < 1 or > 3650
            || value.KeepRuns is < 1 or > 1000 || value.Language != "zh-CN")
            throw new ArgumentException("设置值无效。");
        if (value.EnginePath is { Length: > 0 }) EngineLocator.CheckExecutable(value.EnginePath);
        Write("INSERT INTO settings VALUES('app',$p0) ON CONFLICT(key) DO UPDATE SET value=$p0", Wire.Encode(value));
        foreach (var trigger in Triggers().Where(item => item.Status is "auth_required" or "clock_error"))
            SaveTrigger(trigger with { Status = "pending", NextCheckAt = 0, WaitStartedAt = null });
        Paths.WakeAgent();
    }

    public QuotaSnapshot? LatestQuota() => Read("SELECT value FROM quota_history ORDER BY time DESC LIMIT 1",
        r => Wire.Decode<QuotaSnapshot>(r.GetString(0))).SingleOrDefault();
    public QuotaSnapshot[] QuotaHistory() => Read("SELECT value FROM quota_history ORDER BY time DESC LIMIT 48",
        r => Wire.Decode<QuotaSnapshot>(r.GetString(0)));
    public void SaveQuota(QuotaSnapshot snapshot) => Write("""
        INSERT OR REPLACE INTO quota_history VALUES($p0,$p1); DELETE FROM quota_history WHERE time < $p2
        """, snapshot.FetchedAt, Wire.Encode(snapshot), Wire.Now - 604800);
    public void Audit(string category, string detail)
    {
        Write("INSERT INTO audit(time,category,detail) VALUES($p0,$p1,$p2)", Wire.Now, category, detail);
        AppendAudit(category == "dedup" ? "audit_dedup" : "activity", new { time = Wire.Now, category, detail });
    }
    public void SyncLog(string status, string detail)
    {
        Write("INSERT INTO scheduler_sync_log(time,status,detail) VALUES($p0,$p1,$p2)", Wire.Now, status, detail);
        AppendAudit("scheduler_sync", new { time = Wire.Now, status, detail });
    }
    private void AppendAudit(string name, object data)
    {
        var day = DateTime.UtcNow.ToString("yyyyMMdd");
        var path = Path.Combine(Paths.Audit, $"{name}-{day}.log");
        StatePaths.RejectLinks(path);
        using var lease = Paths.TryLock("audit-" + name);
        if (lease is null || (System.IO.File.Exists(path) && new FileInfo(path).Length > 4_000_000)) return;
        System.IO.File.AppendAllText(path, Wire.Encode(data) + "\n");
    }
    public void Retain()
    {
        var settings = Settings();
        var cutoff = Wire.Now - settings.RetentionDays * 86400L;
        foreach (var id in Read("""
            SELECT id FROM (SELECT id,finished_at,ROW_NUMBER() OVER (PARTITION BY job_id ORDER BY finished_at DESC,rowid DESC) AS rank
                FROM runs WHERE finished_at IS NOT NULL AND status!='uncertain')
            WHERE finished_at < $p0 AND rank > $p1
            """, r => r.GetString(0), cutoff, settings.KeepRuns))
        {
            try
            {
                foreach (var kind in RunLog.Files)
                    System.IO.File.Delete(Paths.Log(id, kind));
            }
            catch (IOException) { continue; }
            // Keep the unique slot/fire identities as tombstones after removing run details.
            using var db = Open();
            using var tx = db.BeginTransaction();
            Exec(db, "INSERT OR IGNORE INTO run_tombstones SELECT run_key FROM runs WHERE id=$p0", tx, id);
            Exec(db, "DELETE FROM attempts WHERE run_id=$p0; DELETE FROM runs WHERE id=$p0", tx, id);
            tx.Commit();
        }
        Write("DELETE FROM audit WHERE time < $p0; DELETE FROM scheduler_sync_log WHERE time < $p0", cutoff);
        foreach (var path in Directory.EnumerateFiles(Paths.Audit, "*.log")
            .Where(path => new DateTimeOffset(System.IO.File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds() < cutoff))
        {
            StatePaths.RejectLinks(path);
            System.IO.File.Delete(path);
        }
    }
    public bool WasRetained(string key)
    {
        using var db = Open();
        return Scalar(db, "SELECT 1 FROM run_tombstones WHERE run_key=$p0", null, key) is not null;
    }
}
