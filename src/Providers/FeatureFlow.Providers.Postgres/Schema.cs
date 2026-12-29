using FeatureFlow.Providers.Shared;
using Npgsql;

namespace FeatureFlow.Providers.Postgres;

/// <summary>
/// Applies the record store's schema (<see cref="SqlRecordSchema"/>) at first use: the database's <c>ff_schema</c> table holds
/// the number of the last script applied. A transaction-scoped advisory lock lets several hosts start at once.
/// </summary>
static class Schema
{
    /// <summary>An arbitrary key for <c>pg_advisory_xact_lock</c>, so only one host applies a script at a time.</summary>
    const long LockKey = 0x46_46_5F_53_43_48_45_4D; // "FF_SCHEM"

    static readonly IReadOnlyList<string> Scripts = SqlRecordSchema.Scripts(PostgresRecordStore.Dialect);

    /// <summary>The schema version this build writes.</summary>
    public static int Latest => Scripts.Count;

    public static async Task ApplyAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Run(connection, tx, $"SELECT pg_advisory_xact_lock({LockKey})", ct);
        await Run(connection, tx, "CREATE TABLE IF NOT EXISTS ff_schema (version integer NOT NULL)", ct);
        await using var read = new NpgsqlCommand("SELECT max(version) FROM ff_schema", connection, tx);
        var applied = await read.ExecuteScalarAsync(ct) is int v ? v : 0;
        if (applied > Latest)
            throw new InvalidOperationException($"the record store's schema is version {applied}, newer than this build's {Latest}: run a newer build");
        for (var version = applied + 1; version <= Latest; version++)
        {
            await Run(connection, tx, Scripts[version - 1], ct);
            await Run(connection, tx, $"INSERT INTO ff_schema VALUES ({version})", ct);
        }

        await tx.CommitAsync(ct);
    }

    static async Task Run(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync(ct);
    }
}
