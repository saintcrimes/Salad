using System.Text.Json;
using Microsoft.Data.Sqlite;
using Salad.Core;

namespace Salad.Cli;

public sealed record Attempt(string TaskId, int Number, string State, string? Detail, string? CommitId,
    string? BaseId, string? Workspace, string? Branch = null, TaskResult? Result = null, int Version = 1);
public sealed record RunInfo(string Id, string PlanId, string Baseline, int Parallelism, bool Cancelled, int Version = 1);

public sealed class Store(string directory)
{
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "state.db"), Pooling = false, DefaultTimeout = 15
        }.ToString());
        db.Open();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$p" + i, values[i] ?? DBNull.Value);
        return cmd;
    }

    private static int Change(SqliteConnection db, SqliteTransaction tx, string sql, params object?[] values)
    {
        using var cmd = Command(db, sql, values);
        cmd.Transaction = tx;
        return cmd.ExecuteNonQuery();
    }

    public void Init()
    {
        using var db = Open();
        int ReadVersion(SqliteTransaction? transaction = null)
        {
            using var version = Command(db, "PRAGMA user_version");
            version.Transaction = transaction;
            return Convert.ToInt32(version.ExecuteScalar());
        }
        const int currentSchema = 3;
        var observed = ReadVersion();
        if (observed > currentSchema) throw new InvalidDataException("Newer Salad database. Upgrade the CLI.");
        if (observed == currentSchema) return;
        using var wal = Command(db, "PRAGMA journal_mode=WAL");
        wal.ExecuteScalar();
        using var tx = db.BeginTransaction();
        var schema = ReadVersion(tx);
        if (schema > currentSchema) throw new InvalidDataException("Newer Salad database. Upgrade the CLI.");
        if (schema == 0)
            Change(db, tx, """
                CREATE TABLE projects(version INTEGER PRIMARY KEY CHECK(version=1),created TEXT);
                INSERT INTO projects VALUES(1,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
                CREATE TABLE plans(id TEXT PRIMARY KEY,json TEXT NOT NULL);
                CREATE TABLE runs(id TEXT PRIMARY KEY,plan TEXT,baseline TEXT,parallelism INTEGER,cancel INTEGER DEFAULT 0);
                CREATE TABLE attempts(run TEXT,task TEXT,n INTEGER,state TEXT,detail TEXT,sha TEXT,base TEXT,workspace TEXT,PRIMARY KEY(run,task,n));
                CREATE TABLE events(id INTEGER PRIMARY KEY,run TEXT,task TEXT,time TEXT,kind TEXT,message TEXT);
                """);
        if (schema < 2)
            Change(db, tx, """
                ALTER TABLE attempts ADD COLUMN branch TEXT;
                ALTER TABLE attempts ADD COLUMN result TEXT;
                CREATE INDEX events_run ON events(run,id);
                """);
        if (schema < 3)
            Change(db, tx, """
                ALTER TABLE projects ADD COLUMN planner TEXT NOT NULL DEFAULT 'fake';
                PRAGMA user_version=3;
                """);
        tx.Commit();
    }

    private int Write(string sql, params object?[] values)
    {
        using var db = Open();
        using var cmd = Command(db, sql, values);
        return cmd.ExecuteNonQuery();
    }

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> map, params object?[] values)
    {
        using var db = Open();
        using var cmd = Command(db, sql, values);
        using var r = cmd.ExecuteReader();
        List<T> rows = [];
        while (r.Read()) rows.Add(map(r));
        return rows;
    }

    public string Planner() => Read("SELECT planner FROM projects WHERE version=1", r => r.GetString(0)).Single();

    public void SetPlanner(string name) => Write("UPDATE projects SET planner=$p0 WHERE version=1", name);

    public void Save(Plan p)
    {
        string json = JsonSerializer.Serialize(p, Plan.Json);
        if (Write("INSERT INTO plans VALUES($p0,$p1) ON CONFLICT(id) DO NOTHING", p.Id, json) == 0
            && JsonSerializer.Serialize(Load(p.Id), Plan.Json) != json)
            throw new InvalidDataException("That plan ID already has different content. Choose a new ID for the revision.");
    }
    public Plan Load(string id) => Read("SELECT json FROM plans WHERE id=$p0", r =>
        JsonSerializer.Deserialize<Plan>(r.GetString(0), Plan.Json)!, id).SingleOrDefault() ?? throw new InvalidDataException("Unknown plan.");
    public RunInfo Run(string id) => Read("SELECT id,plan,baseline,parallelism,cancel FROM runs WHERE id=$p0", r =>
        new RunInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetBoolean(4)), id)
        .SingleOrDefault() ?? throw new InvalidDataException("Unknown run.");

    public void Create(RunInfo run, Plan plan)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Change(db, tx, "INSERT INTO runs VALUES($p0,$p1,$p2,$p3,0)", run.Id, plan.Id, run.Baseline, run.Parallelism);
        foreach (var t in plan.Tasks)
            Change(db, tx, "INSERT INTO attempts(run,task,n,state) VALUES($p0,$p1,1,'Pending')", run.Id, t.Id);
        AddEvent(db, tx, run.Id, "", "Created", "Run created.");
        tx.Commit();
    }

    public List<Attempt> Attempts(string run) => Read("""
        SELECT task,n,state,detail,sha,base,workspace,branch,result FROM attempts WHERE run=$p0 ORDER BY task,n
        """, r => new Attempt(r.GetString(0), r.GetInt32(1), r.GetString(2), Optional(r, 3), Optional(r, 4),
            Optional(r, 5), Optional(r, 6), Optional(r, 7), r.IsDBNull(8) ? null :
                JsonSerializer.Deserialize<TaskResult>(r.GetString(8), Plan.Json)), run);
    private static string? Optional(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public Dictionary<string, Attempt> Latest(string run) => Attempts(run).GroupBy(a => a.TaskId)
        .ToDictionary(g => g.Key, g => g.Last());

    public void Workspace(string run, Attempt a, string tree, string branch, string baseline) =>
        Write("UPDATE attempts SET workspace=$p0,branch=$p1,base=$p2 WHERE run=$p3 AND task=$p4 AND n=$p5",
            tree, branch, baseline, run, a.TaskId, a.Number);

    public void Move(string run, Attempt a, string next, string? detail = null, string? sha = null, TaskResult? result = null)
    {
        if (!Transitions.Allows(a.State, next)) throw new InvalidOperationException($"Invalid transition {a.State} -> {next}");
        using var db = Open();
        using var tx = db.BeginTransaction();
        int rows = Change(db, tx, """
            UPDATE attempts SET state=$p0,detail=$p1,sha=$p2,result=$p3 WHERE run=$p4 AND task=$p5 AND n=$p6 AND state=$p7
            """, next, detail, sha, result == null ? null : JsonSerializer.Serialize(result, Plan.Json), run, a.TaskId, a.Number, a.State);
        if (rows != 1) throw new InvalidOperationException("Concurrent attempt transition.");
        AddEvent(db, tx, run, a.TaskId, "State", $"Attempt {a.Number}: {next}");
        tx.Commit();
    }

    public bool RequestCancel(string run) => Write("""
        UPDATE runs SET cancel=1 WHERE id=$p0 AND EXISTS
        (SELECT 1 FROM attempts WHERE run=$p0 AND state IN ('Pending','Ready','Running'))
        """, run) > 0;

    // The caller holds the project coordinator lock before reconciliation or retry.
    public void Reconcile()
    {
        // Only the latest attempt can be unfinished. A retry always starts a fresh
        // row after the prior attempt has reached a terminal state.
        var stale = Read("""
            SELECT a.run,a.task,a.n,a.state FROM attempts a JOIN runs r ON r.id=a.run
            WHERE a.state='Running' OR (r.cancel=1 AND a.state IN ('Pending','Ready'))
            ORDER BY a.run,a.task
            """, r => (Run: r.GetString(0), Task: r.GetString(1), Number: r.GetInt32(2), State: r.GetString(3)));
        foreach (var row in stale)
        {
            var attempt = new Attempt(row.Task, row.Number, row.State, null, null, null, null);
            if (row.State == "Running")
                Move(row.Run, attempt, "Interrupted", "Coordinator stopped before the outcome was recorded.");
            else
                Move(row.Run, attempt, "Cancelled", "Cancellation was recorded before launch.");
        }
    }

    public void PrepareResume(string run, IReadOnlyCollection<string> retry)
    {
        var latest = Latest(run);
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var id in retry.Distinct())
        {
            if (!latest.TryGetValue(id, out var a) || a.State is not ("Interrupted" or "Failed" or "Cancelled") || a.Number >= 3)
                throw new InvalidDataException($"Cannot retry {id}. Inspect status; the limit is three attempts.");
            Change(db, tx, "INSERT INTO attempts(run,task,n,state) VALUES($p0,$p1,$p2,'Pending')", run, id, a.Number + 1);
            AddEvent(db, tx, run, id, "Retry", $"Authorized attempt {a.Number + 1}.");
        }
        if (retry.Count > 0) Change(db, tx, "UPDATE runs SET cancel=0 WHERE id=$p0", run);
        tx.Commit();
    }

    private static void AddEvent(SqliteConnection db, SqliteTransaction tx, string run, string task, string kind, string message) =>
        Change(db, tx, "INSERT INTO events(run,task,time,kind,message) VALUES($p0,$p1,$p2,$p3,$p4)",
            run, task, DateTimeOffset.UtcNow.ToString("O"), kind, message);

    public void Event(string run, string task, string kind, string message) =>
        Write("INSERT INTO events(run,task,time,kind,message) VALUES($p0,$p1,$p2,$p3,$p4)",
            run, task, DateTimeOffset.UtcNow.ToString("O"), kind, message);

    public void RecordReview(string run, Attempt attempt, string? decision, string? evidence)
    {
        if (attempt.State != "Succeeded" || attempt.CommitId == null)
            throw new InvalidDataException("Review evidence needs a completed task commit.");
        if (decision is not (null or "approved" or "changes-requested") ||
            (decision == null && string.IsNullOrWhiteSpace(evidence)) || evidence is { Length: > 2048 })
            throw new InvalidDataException("Supply an approved or changes-requested decision, or up to 2048 characters of test evidence.");
        var entry = new HumanReview(attempt.TaskId, attempt.Number, attempt.CommitId, decision,
            evidence == null ? null : Diagnostics.Safe(evidence), DateTimeOffset.UtcNow);
        Event(run, attempt.TaskId, "Review", JsonSerializer.Serialize(entry, Plan.Json));
    }

    public List<HumanReview> Reviews(string run) => Read("SELECT message FROM events WHERE run=$p0 AND kind='Review' ORDER BY id",
        r => JsonSerializer.Deserialize<HumanReview>(r.GetString(0), Plan.Json)!, run);

    public List<RunEvent> Events(string run, string? task) => Read(
        "SELECT id,task,time,kind,message FROM events WHERE run=$p0 AND ($p1 IS NULL OR task=$p1) ORDER BY id",
        r => new RunEvent(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)), run, task);
}
