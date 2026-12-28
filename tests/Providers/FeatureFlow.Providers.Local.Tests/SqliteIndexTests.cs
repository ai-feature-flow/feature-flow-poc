using System.Text.RegularExpressions;
using FeatureFlow.Providers.Postgres;
using Microsoft.Data.Sqlite;

namespace FeatureFlow.Providers.Local.Tests;

/// <summary>The SQLite store has every index the Postgres scripts create, and no other. Reads the scripts' text, so it needs no Postgres.</summary>
public sealed class SqliteIndexTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-indexes-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_new_and_an_existing_sqlite_database_have_the_postgres_indexes()
    {
        var expected = Schema.Scripts.SelectMany(s => Regex.Matches(s, @"CREATE (UNIQUE )?INDEX [^;]+")).Select(m => InSqlite(m.Value)).Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(expected);
        var path = Path.Combine(folder, "records.db");
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");

        _ = new SqliteRecordStore(path);
        connection.Open();
        Assert.Equal(expected, Indexes(connection).Select(i => i.Sql));

        // A database made before the indexes were: its tables are there, the indexes are not.
        foreach (var (name, _) in Indexes(connection))
        {
            using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP INDEX {name}";
            drop.ExecuteNonQuery();
        }

        Assert.Empty(Indexes(connection));
        _ = new SqliteRecordStore(path);
        Assert.Equal(expected, Indexes(connection).Select(i => i.Sql));
    }

    /// <summary>Without statistics SQLite reads the whole organisation in key order to save a sort, and leaves these indexes unused.</summary>
    [Fact]
    public void Reads_of_an_existing_database_use_its_indexes()
    {
        var path = Path.Combine(folder, "records.db");
        _ = new SqliteRecordStore(path);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using (var fill = connection.CreateCommand())
        {
            fill.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) INSERT INTO runs SELECT 'default', 'r' || i, 'r' || (i / 10), i, '{}' FROM n;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) INSERT INTO sessions SELECT 'default', 's' || i, 'r' || (i / 10), '{}' FROM n;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) INSERT INTO agent_keyed SELECT 'default', 'question', 'q' || i, 's' || (i / 10), '{}' FROM n;
                """;
            fill.ExecuteNonQuery();
        }

        _ = new SqliteRecordStore(path);

        using var reopened = new SqliteConnection($"Data Source={path};Pooling=False");
        reopened.Open();
        Assert.Contains("runs_parent", Plan(reopened, "SELECT body FROM runs WHERE org_id = $o AND parent_run_id = $f ORDER BY run_id"));
        Assert.Contains("sessions_run", Plan(reopened, "SELECT body FROM sessions WHERE org_id = $o AND run_id = $f ORDER BY session_id"));
        Assert.Contains("agent_keyed_step", Plan(reopened, "SELECT body FROM agent_keyed WHERE org_id = $o AND kind = 'question' AND step_key = $f ORDER BY key"));
    }

    static string Plan(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        command.Parameters.AddWithValue("$o", "default");
        command.Parameters.AddWithValue("$f", "r1");
        using var reader = command.ExecuteReader();
        var steps = new List<string>();
        while (reader.Read())
            steps.Add(reader.GetString(3));
        return string.Join("; ", steps);
    }

    /// <summary>A Postgres index as SQLite writes it: JSON access and booleans differ. Direction is left out, since either store reads an index both ways.</summary>
    static string InSqlite(string sql) => WithoutDirection(sql)
        .Replace("(body->>'actor')", "json_extract(body, '$.actor')", StringComparison.Ordinal)
        .Replace("WHERE open", "WHERE open = 1", StringComparison.Ordinal);

    static string WithoutDirection(string sql) => sql.Replace(" DESC", "", StringComparison.Ordinal);

    /// <summary>The indexes made by CREATE INDEX; those SQLite makes for a key have no SQL.</summary>
    static List<(string Name, string Sql)> Indexes(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL";
        using var reader = command.ExecuteReader();
        var list = new List<(string Name, string Sql)>();
        while (reader.Read())
            list.Add((reader.GetString(0), WithoutDirection(reader.GetString(1))));
        return [.. list.OrderBy(i => i.Sql, StringComparer.Ordinal)];
    }

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
