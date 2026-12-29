using System.Data.Common;
using System.Text.RegularExpressions;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;
using Npgsql;

namespace FeatureFlow.Providers.Postgres;

/// <summary>
/// The record store on Postgres (docs/06 section 3.12; the small-company profile, docs/07 section 6): a
/// <see cref="SqlRecordStore"/> with Postgres's dialect. The connection string is a secret, resolved when the store is first
/// used; the schema is created or migrated then (<see cref="Schema"/>).
/// </summary>
public sealed class PostgresRecordStore(Func<CancellationToken, Task<ProviderResult<string>>> connectionString) : SqlRecordStore(Dialect), IAsyncDisposable
{
    /// <summary>An arbitrary key for <c>pg_advisory_xact_lock</c>, held from the first change row a transaction writes until it commits.</summary>
    const long ChangesLockKey = 0x46_46_5F_43_48_41_4E_47; // "FF_CHANG"

    internal static readonly SqlDialect Dialect = new()
    {
        JsonType = "jsonb",
        TimeType = "timestamptz",
        BooleanType = "boolean",
        Identity = "bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY",
        Now = "now()",
        AddColumn = (table, column) => $"ALTER TABLE {table} ADD COLUMN IF NOT EXISTS {column};",
        Ordinal = " COLLATE \"C\"",
        JsonObject = "jsonb_build_object",
        JsonArray = "jsonb_agg",
        Field = (body, field) => $"{body}->>'{field}'",
        Texts = array => $"SELECT jsonb_array_elements_text(CAST({array} AS jsonb))",
        Closed = table => $"jsonb_set(jsonb_set({table}.body, '{{open}}', 'false'), '{{updatedAt}}', excluded.body->'updatedAt')",
        Body = WithoutNul,
        LockChanges = $"SELECT pg_advisory_xact_lock({ChangesLockKey})",
    };

    readonly SemaphoreSlim opening = new(1, 1);
    NpgsqlDataSource? source;

    public override ProviderDescription Describe() => new("record_store", "postgres", "0.1.0");

    public async ValueTask DisposeAsync()
    {
        if (source is not null)
            await source.DisposeAsync();
    }

    protected override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (source is null)
        {
            await opening.WaitAsync(cancellationToken);
            try
            {
                if (source is null)
                {
                    var resolved = await connectionString(cancellationToken);
                    if (!resolved.Ok)
                        throw new ProviderException(resolved.Error!);
                    var created = NpgsqlDataSource.Create(resolved.Value!);
                    await using (var connection = await created.OpenConnectionAsync(cancellationToken))
                        await Schema.ApplyAsync(connection, cancellationToken);
                    source = created;
                }
            }
            finally
            {
                opening.Release();
            }
        }

        return await source.OpenConnectionAsync(cancellationToken);
    }

    /// <summary>
    /// docs/06 section 1.1: a database that cannot be reached is <c>unreachable</c> and one that refuses the statement
    /// <c>server_error</c>, both infrastructure, so the engine retries without using an attempt. A missing or wrong
    /// connection secret is the secrets provider's error, passed on.
    /// </summary>
    protected override ProviderException? Expected(DbException error) => error switch
    {
        PostgresException { SqlState: "28P01" or "28000" } e => ProviderCall.Failure("unauthenticated", $"Postgres refused the login: {e.MessageText}"),
        PostgresException e => ProviderCall.Failure("server_error", $"Postgres: {e.SqlState} {e.MessageText}"),
        NpgsqlException e => ProviderCall.Failure("unreachable", $"Postgres: {e.Message}"),
        _ => null,
    };

    /// <summary>
    /// A record's JSON for a <c>jsonb</c> column, which refuses the NUL character (SQLSTATE 22P05): an escaped NUL becomes
    /// U+FFFD, so text from outside (an agent's report, a reviewer's finding) never leaves a record unwritable (LOG 290).
    /// A literal backslash before <c>u0000</c> is left alone.
    /// </summary>
    static string WithoutNul(string json) => EscapedNul.Replace(json, @"$1\uFFFD");

    static readonly Regex EscapedNul = new(@"(?<!\\)((?:\\\\)*)\\u0000", RegexOptions.Compiled);
}
