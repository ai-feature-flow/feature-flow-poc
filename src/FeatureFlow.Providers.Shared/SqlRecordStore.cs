using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Shared;

/// <summary>What a SQL database writes differently from another, for <see cref="SqlRecordStore"/> and <see cref="SqlRecordSchema"/>.</summary>
public sealed record SqlDialect
{
    /// <summary>The column type of a record's body, to which its JSON text is cast.</summary>
    public required string JsonType { get; init; }

    public required string TimeType { get; init; }

    public required string BooleanType { get; init; }

    /// <summary>The type and constraints of an <c>id</c> column that numbers rows as they are inserted.</summary>
    public required string Identity { get; init; }

    /// <summary>The time now, as a <see cref="TimeType"/>.</summary>
    public required string Now { get; init; }

    /// <summary>
    /// The statement adding a column (its definition the second argument) to a table that may have it already, or an empty one
    /// where the database has none and the store adds the column itself.
    /// </summary>
    public required Func<string, string, string> AddColumn { get; init; }

    /// <summary>What follows a text expression in ORDER BY to order it ordinally, when the database does not by itself.</summary>
    public string Ordinal { get; init; } = "";

    /// <summary>The function making a JSON object of names and values.</summary>
    public required string JsonObject { get; init; }

    /// <summary>The aggregate making a JSON array of its rows.</summary>
    public required string JsonArray { get; init; }

    /// <summary>A body, as a JSON value inside another.</summary>
    public Func<string, string> Json { get; init; } = body => body;

    /// <summary>A field of a body (the first argument), as text. An index on a field is on this same expression.</summary>
    public required Func<string, string, string> Field { get; init; }

    /// <summary>A query for the texts of a JSON array of text (the argument, a parameter's name), a row each.</summary>
    public required Func<string, string> Texts { get; init; }

    /// <summary>A condition that a boolean column is true. The index of the open waits is on this same expression.</summary>
    public Func<string, string> IsTrue { get; init; } = column => column;

    /// <summary>The body kept in a table, with <c>open</c> false and the <c>updatedAt</c> of the closing record, <c>excluded</c>.</summary>
    public required Func<string, string> Closed { get; init; }

    /// <summary>A parameter's value as the database's client takes it.</summary>
    public Func<object?, object?> Value { get; init; } = value => value;

    /// <summary>A record's JSON text as the database accepts it.</summary>
    public Func<string, string> Body { get; init; } = json => json;

    /// <summary>
    /// A statement run before a batch's first change is written, holding other writers back until the batch commits, so that the
    /// numbers of the changes are in commit order. Null for a database with one writer at a time.
    /// </summary>
    public string? LockChanges { get; init; }
}

/// <summary>
/// The record store over a SQL database (docs/06 section 3.12). Every kind is written by its declared rule and every named
/// query built from its declaration (<see cref="RecordKinds"/>, <see cref="RecordQueries"/>); the open waits, the ledger with
/// its history and the changes are written here. A database adds its <see cref="SqlDialect"/>, how it is opened, with the
/// tables of <see cref="SqlRecordSchema"/> made, and which of its errors are expected. Every key starts with <c>org_id</c>
/// (docs/02 section 5).
/// </summary>
public abstract class SqlRecordStore(SqlDialect dialect) : IRecordStoreProvider
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One organisation per installation; the key is there from the start (docs/02 section 5).</summary>
    const string Org = "default";

    public abstract ProviderDescription Describe();

    /// <summary>An open connection to a database that has its tables.</summary>
    protected abstract Task<DbConnection> OpenAsync(CancellationToken cancellationToken);

    /// <summary>The provider error a database error is passed on as (docs/06 section 1.1), or null to let it through.</summary>
    protected virtual ProviderException? Expected(DbException error) => null;

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        RunAsync(async connection =>
        {
            await ExecuteAsync(connection, null, "SELECT 1", [], cancellationToken);
            return default(Unit);
        }, cancellationToken);

    public Task<ProviderResult<Unit>> AppendAsync(RecordBatch records, CancellationToken cancellationToken) =>
        RunAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var kind in RecordKinds.All)
                foreach (var record in kind.Of(records) ?? [])
                    await WriteAsync(connection, transaction, kind, record, cancellationToken);
            await AppendChangesAsync(connection, transaction, records, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return default(Unit);
        }, cancellationToken);

    public Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        var (sql, args) = queryName switch
        {
            Queries.Changes or Queries.LatestChange => Native<T, ChangeRecord>(queryName, Changes(queryName, parameters)),
            Queries.ActiveTrees => Native<T, RunRecord>(queryName, (RunTrees("IN"), [])),
            Queries.FinishedTrees => Native<T, RunRecord>(queryName, (RunTrees("NOT IN", " LIMIT @l OFFSET @s"),
                [("@l", QueryVariant.Page(parameters)), ("@s", long.Parse(parameters.GetValueOrDefault("offset", "0"), CultureInfo.InvariantCulture))])),
            Queries.OpenWaits => Native<T, OpenWaitRecord>(queryName, (OpenWaits(), [])),
            Queries.Ledger => Native<T, LedgerRecord>(queryName, (Ledger(), [("@r", parameters["run_id"])])),
            _ => Select(RecordQueries.For<T>(queryName), parameters),
        };
        return RunAsync<IReadOnlyList<T>>(async connection =>
        {
            await using var command = Command(connection, null, sql, args);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var list = new List<T>();
            while (await reader.ReadAsync(cancellationToken))
                list.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), Json)!);
            return list;
        }, cancellationToken);
    }

    Task<ProviderResult<T>> RunAsync<T>(Func<DbConnection, Task<T>> work, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            try
            {
                await using var connection = await OpenAsync(cancellationToken);
                return await work(connection);
            }
            catch (DbException e) when (Expected(e) is { } expected)
            {
                throw expected;
            }
        });

    DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, IEnumerable<(string, object?)> parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters.Prepend(("@o", Org)))
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = dialect.Value(value) ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    async Task ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql, IEnumerable<(string, object?)> parameters, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, sql, parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>One record by its kind's rule (<see cref="WriteRule"/>).</summary>
    Task WriteAsync(DbConnection connection, DbTransaction transaction, RecordKind kind, object record, CancellationToken cancellationToken)
    {
        var rule = kind.RuleFor(record);
        var columns = kind.AllColumns.ToList();
        var shared = kind.Discriminator is null ? "" : "kind, ";
        var names = shared + string.Concat(columns.Select(c => c.Name + ", "));
        var values = (kind.Discriminator is null ? "" : "@d, ") + string.Concat(columns.Select((_, i) => $"@c{i}, "));
        var update = string.Concat(kind.Columns.Select(c => $"{c.Name} = excluded.{c.Name}, "));
        var sql = $"INSERT INTO {kind.Table} (org_id, {names}body) VALUES (@o, {values}CAST(@b AS {dialect.JsonType}))" + rule switch
        {
            WriteRule.Append => "",
            WriteRule.KeepFirst => " ON CONFLICT DO NOTHING",
            _ => $" ON CONFLICT (org_id, {shared}{string.Join(", ", kind.Key.Select(c => c.Name))}) DO UPDATE SET {update}body = "
                 + (rule == WriteRule.CloseKeepsOpening ? dialect.Closed(kind.Table) : "excluded.body")
                 + (rule == WriteRule.ReplaceIfNotOlder ? $" WHERE excluded.updated_at >= {kind.Table}.updated_at" : ""),
        };
        return ExecuteAsync(connection, transaction, sql,
        [
            ("@b", dialect.Body(JsonSerializer.Serialize(record, kind.Record, Json))),
            .. Discriminator(kind),
            .. columns.Select((c, i) => ($"@c{i}", c.Value(record))),
        ], cancellationToken);
    }

    static (string, object?)[] Discriminator(RecordKind kind) => kind.Discriminator is { } d ? [("@d", d)] : [];

    static (string, (string, object?)[]) Native<T, TRecord>(string queryName, (string, (string, object?)[]) query) =>
        typeof(T) == typeof(TRecord) ? query : throw new ArgumentException($"query {queryName} returns {typeof(TRecord).Name}, not {typeof(T).Name}");

    /// <summary>A declared query (<see cref="RecordQueries"/>) as SQL: its variant's filters, a run tree by parent links, its order and limit.</summary>
    (string, (string, object?)[]) Select(RecordQuery query, IReadOnlyDictionary<string, string> parameters)
    {
        var variant = query.VariantFor(parameters);
        var where = new List<string> { "org_id = @o" };
        var args = new List<(string, object?)>(Discriminator(query.Kind));
        var tree = "";
        if (query.Kind.Discriminator is not null)
            where.Add("kind = @d");
        foreach (var (filter, i) in variant.Filters.Select((f, i) => (f, i)))
        {
            if (query.Argument(filter, parameters) is not { } value)
                continue;
            args.Add(($"@f{i}", value));
            if (variant.RunTree && filter.Field == "run_id")
            {
                tree = Tree(Named($"@f{i}"));
                where.Add("run_id IN (SELECT id FROM tree)");
                continue;
            }

            var field = filter.BodyField ? dialect.Field("body", filter.Field) : filter.Field;
            where.Add(filter.Op switch
            {
                FilterOp.After => $"{field} > @f{i}",
                FilterOp.OneOf => $"{field} IN ({dialect.Texts($"@f{i}")})",
                _ => $"{field} = @f{i}",
            });
        }

        string Order(string column) =>
            (column == QueryVariant.Insertion ? "id" : query.Kind.Column(column).Type == typeof(string) ? column + dialect.Ordinal : column)
            + (variant.Descending ? " DESC" : "");
        var order = variant.OrderBy.Count == 0 ? "" : " ORDER BY " + string.Join(", ", variant.OrderBy.Select(Order));
        var limit = variant.LimitFor(parameters) is { } l ? $" LIMIT {l}" : "";
        return ($"{tree}SELECT body FROM {query.Kind.Table} WHERE {string.Join(" AND ", where)}{order}{limit}", [.. args]);
    }

    /// <summary>The run a parameter names, as the root of a <see cref="Tree"/>.</summary>
    static string Named(string run) => $"SELECT CAST({run} AS text)";

    /// <summary>The runs whose ids <paramref name="roots"/> selects and their descendants, by parent links.</summary>
    static string Tree(string roots) =>
        $"WITH RECURSIVE tree(id) AS ({roots} UNION SELECT runs.run_id FROM runs JOIN tree ON runs.parent_run_id = tree.id WHERE runs.org_id = @o) ";

    /// <summary>
    /// Every run of the trees whose root's status <paramref name="isActive"/> (<c>IN</c> or <c>NOT IN</c>) those of a run still
    /// going (<see cref="Queries.ActiveTrees"/>, <see cref="Queries.FinishedTrees"/>); <paramref name="page"/> limits the roots.
    /// </summary>
    string RunTrees(string isActive, string page = "")
    {
        var order = $"ORDER BY updated_at DESC, run_id{dialect.Ordinal}";
        var roots = $"SELECT run_id FROM runs WHERE org_id = @o AND parent_run_id IS NULL AND {dialect.Field("body", "status")} {isActive} ('starting', 'running') {order}{page}";
        return $"{Tree($"SELECT run_id FROM ({roots}) AS roots")}SELECT body FROM runs WHERE org_id = @o AND run_id IN (SELECT id FROM tree) {order}";
    }

    /// <summary>A run's ledger and its history (<see cref="Queries.Ledger"/>), in one statement so that both are of one moment.</summary>
    string Ledger()
    {
        string Bodies(string table, string order) =>
            $"(SELECT coalesce({dialect.JsonArray}({dialect.Json("body")} ORDER BY {order}), '[]') FROM {table} WHERE org_id = @o AND run_id IN (SELECT id FROM tree))";
        return $"""
            {Tree(Named("@r"))}SELECT {dialect.JsonObject}(
                'findings', {dialect.Json(Bodies("findings", $"run_id{dialect.Ordinal}, finding_id{dialect.Ordinal}"))},
                'events', {dialect.Json(Bodies("finding_events", "id"))})
            """;
    }

    /// <summary>
    /// Every open wait of a <c>starting</c> or <c>running</c> run, with the run, oldest first, at most 500
    /// (<see cref="Queries.OpenWaits"/>), for <c>GET /attention</c>.
    /// </summary>
    string OpenWaits() => $"""
        SELECT {dialect.JsonObject}('wait', {dialect.Json("w.body")}, 'run', {dialect.Json("r.body")})
        FROM waits w JOIN runs r ON r.org_id = w.org_id AND r.run_id = w.run_id
        WHERE w.org_id = @o AND {dialect.IsTrue("w.open")} AND {dialect.Field("r.body", "status")} IN ('starting', 'running')
        ORDER BY {dialect.Field("w.body", "updatedAt")}{dialect.Ordinal}, w.run_id{dialect.Ordinal}, w.wait_id{dialect.Ordinal}
        LIMIT 500
        """;

    /// <summary>
    /// The batch's changes (<see cref="ChangeKinds.Of"/>), which <c>GET /events</c> reports, last in its transaction. Numbers
    /// must be in commit order: were they not, a transaction that took number 10 could commit after one that took 11, and a
    /// reader that had read 11 would never see 10. <see cref="SqlDialect.LockChanges"/> is held only from here to the commit.
    /// </summary>
    internal async Task AppendChangesAsync(DbConnection connection, DbTransaction transaction, RecordBatch records, CancellationToken cancellationToken)
    {
        var changes = ChangeKinds.Of(records);
        if (changes.Count == 0)
            return;
        if (dialect.LockChanges is { } hold)
            await ExecuteAsync(connection, transaction, hold, [], cancellationToken);
        foreach (var (runId, kind, waitId, stepId) in changes)
            await ExecuteAsync(connection, transaction, $"INSERT INTO changes (org_id, run_id, kind, wait_id, step_id, at) VALUES (@o, @r, @k, @w, @s, {dialect.Now})",
                [("@r", runId), ("@k", kind), ("@w", waitId), ("@s", stepId)], cancellationToken);
    }

    (string, (string, object?)[]) Changes(string queryName, IReadOnlyDictionary<string, string> parameters)
    {
        var select = $"SELECT {dialect.JsonObject}('sequence', id, 'runId', run_id, 'kind', kind, 'waitId', wait_id, 'at', at, 'stepId', step_id) FROM changes WHERE org_id = @o";
        return queryName == Queries.LatestChange
            ? (select + " ORDER BY id DESC LIMIT 1", [])
            : (select + " AND id > @a ORDER BY id LIMIT @l",
                [("@a", long.Parse(parameters.GetValueOrDefault("after", "0"), CultureInfo.InvariantCulture)), ("@l", QueryVariant.Page(parameters))]);
    }
}
