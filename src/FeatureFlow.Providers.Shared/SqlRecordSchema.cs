namespace FeatureFlow.Providers.Shared;

/// <summary>
/// The tables and indexes of a <see cref="SqlRecordStore"/>, as numbered scripts in order. A store that records the number
/// applied runs only the later ones, once; one that does not runs them all whenever it opens, so each may be run again. A
/// script is never changed once released, except to the same effect; a new record kind that needs a table adds the next.
/// </summary>
public static class SqlRecordSchema
{
    public static IReadOnlyList<string> Scripts(SqlDialect d) =>
    [
        $"""
        CREATE TABLE IF NOT EXISTS runs (org_id text NOT NULL, run_id text NOT NULL, parent_run_id text, updated_at {d.TimeType} NOT NULL,
            body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id));
        CREATE INDEX IF NOT EXISTS runs_parent ON runs (org_id, parent_run_id);
        CREATE INDEX IF NOT EXISTS runs_updated ON runs (org_id, updated_at DESC);
        CREATE TABLE IF NOT EXISTS waits (org_id text NOT NULL, run_id text NOT NULL, wait_id text NOT NULL, open {d.BooleanType} NOT NULL,
            body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id, wait_id));
        CREATE TABLE IF NOT EXISTS timeline (org_id text NOT NULL, run_id text NOT NULL, sequence bigint NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id, sequence));
        CREATE TABLE IF NOT EXISTS answers (id {d.Identity}, org_id text NOT NULL, run_id text NOT NULL, body {d.JsonType} NOT NULL);
        CREATE INDEX IF NOT EXISTS answers_run ON answers (org_id, run_id);
        CREATE TABLE IF NOT EXISTS locks (org_id text NOT NULL, run_id text NOT NULL, body {d.JsonType} NOT NULL, PRIMARY KEY (org_id, run_id));
        CREATE TABLE IF NOT EXISTS agent_keyed (org_id text NOT NULL, kind text NOT NULL, key text NOT NULL, step_key text NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, kind, key));
        CREATE INDEX IF NOT EXISTS agent_keyed_step ON agent_keyed (org_id, kind, step_key);
        CREATE TABLE IF NOT EXISTS agent_log (id {d.Identity}, org_id text NOT NULL, kind text NOT NULL, step_key text NOT NULL, body {d.JsonType} NOT NULL);
        CREATE INDEX IF NOT EXISTS agent_log_step ON agent_log (org_id, kind, step_key);
        CREATE TABLE IF NOT EXISTS artifacts (id {d.Identity}, org_id text NOT NULL, run_id text NOT NULL, step_id text NOT NULL,
            execution integer NOT NULL, name text NOT NULL, body {d.JsonType} NOT NULL, UNIQUE (org_id, run_id, step_id, execution, name));
        CREATE TABLE IF NOT EXISTS findings (org_id text NOT NULL, run_id text NOT NULL, finding_id text NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id, finding_id));
        CREATE TABLE IF NOT EXISTS finding_events (id {d.Identity}, org_id text NOT NULL, run_id text NOT NULL, finding_id text NOT NULL,
            key text NOT NULL, body {d.JsonType} NOT NULL, UNIQUE (org_id, run_id, finding_id, key));
        CREATE TABLE IF NOT EXISTS overrides (id {d.Identity}, org_id text NOT NULL, run_id text NOT NULL, body {d.JsonType} NOT NULL);
        CREATE INDEX IF NOT EXISTS overrides_run ON overrides (org_id, run_id);
        CREATE TABLE IF NOT EXISTS notifications (id {d.Identity}, org_id text NOT NULL, key text NOT NULL, run_id text NOT NULL,
            body {d.JsonType} NOT NULL, UNIQUE (org_id, key));
        CREATE INDEX IF NOT EXISTS notifications_run ON notifications (org_id, run_id);
        CREATE TABLE IF NOT EXISTS sessions (org_id text NOT NULL, session_id text NOT NULL, run_id text NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, session_id));
        CREATE INDEX IF NOT EXISTS sessions_run ON sessions (org_id, run_id);
        CREATE TABLE IF NOT EXISTS session_checks (org_id text NOT NULL, session_id text NOT NULL, check_id text NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, session_id, check_id));
        """,
        // 2: the open waits of an organisation, for GET /attention (Queries.OpenWaits).
        $"""
        CREATE INDEX IF NOT EXISTS waits_open ON waits (org_id) WHERE {d.IsTrue("open")};
        """,
        // 3: the changes GET /events reports, numbered in commit order (SqlRecordStore.AppendChangesAsync).
        $"""
        CREATE TABLE IF NOT EXISTS changes (id {d.Identity}, org_id text NOT NULL, run_id text NOT NULL, kind text NOT NULL, wait_id text,
            at {d.TimeType} NOT NULL DEFAULT ({d.Now}), step_id text);
        """,
        // 4: the console's records: step counters, pull request state, registered repositories; answers by actor (Queries.RecentAnswers).
        $"""
        CREATE TABLE IF NOT EXISTS step_states (org_id text NOT NULL, run_id text NOT NULL, step_id text NOT NULL, body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id, step_id));
        CREATE TABLE IF NOT EXISTS pull_requests (org_id text NOT NULL, run_id text NOT NULL, repository text NOT NULL, number integer NOT NULL,
            body {d.JsonType} NOT NULL,
            PRIMARY KEY (org_id, run_id, repository, number));
        CREATE TABLE IF NOT EXISTS repositories (org_id text NOT NULL, name text NOT NULL, body {d.JsonType} NOT NULL, PRIMARY KEY (org_id, name));
        CREATE INDEX IF NOT EXISTS answers_actor ON answers (org_id, ({d.Field("body", "actor")}), id DESC);
        """,
        // 5: an agent step's live activity, once per run, step, execution, session and sequence; changes name the step whose activity grew.
        $"""
        CREATE TABLE IF NOT EXISTS activity (org_id text NOT NULL, run_id text NOT NULL, step_id text NOT NULL, execution integer NOT NULL,
            session integer NOT NULL,
            sequence integer NOT NULL, body {d.JsonType} NOT NULL, PRIMARY KEY (org_id, run_id, step_id, execution, session, sequence));
        {d.AddColumn("changes", "step_id text")}
        """,
        // 6: overrides by key, for the roles granted on runs, which every request reads (Queries.OverridesByKey).
        $"""
        CREATE INDEX IF NOT EXISTS overrides_key ON overrides (org_id, ({d.Field("body", "key")}), id);
        """,
        // 7: the roots of the active run trees, which GET /runs reads (Queries.ActiveTrees).
        $"""
        CREATE INDEX IF NOT EXISTS runs_active ON runs (org_id) WHERE parent_run_id IS NULL AND {d.Field("body", "status")} IN ('starting', 'running');
        """,
    ];
}
