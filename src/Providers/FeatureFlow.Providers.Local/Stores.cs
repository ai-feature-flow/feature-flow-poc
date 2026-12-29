using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;
using Microsoft.Data.Sqlite;

namespace FeatureFlow.Providers.Local;

/// <summary>
/// The artifact store on the local filesystem (docs/06 section 3.12; the solo profile, docs/07 section 6).
/// Immutable and content-addressed: a blob is stored once under the SHA-256 of its bytes.
/// </summary>
public sealed class FileSystemArtifactStore(string root) : IArtifactStoreProvider
{
    public string Root { get; } = root;

    public ProviderDescription Describe() => new("artifact_store", "filesystem", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        return Task.FromResult(ProviderResult<Unit>.Success(default));
    }

    public async Task<ProviderResult<ArtifactRef>> PutAsync(Stream content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Root);
        var temp = Path.Combine(Root, $".put-{Guid.NewGuid():N}");
        string hex;
        await using (var file = File.Create(temp))
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            hex = Convert.ToHexStringLower(sha.GetHashAndReset());
        }

        var target = PathOf(hex);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
            File.Delete(temp);
        else
            File.Move(temp, target, overwrite: true);
        return ProviderResult<ArtifactRef>.Success(new ArtifactRef("sha256:" + hex));
    }

    public Task<ProviderResult<Stream>> GetAsync(ArtifactRef reference, CancellationToken cancellationToken)
    {
        if (Hex(reference) is not { } hex || !File.Exists(PathOf(hex)))
            return Task.FromResult(ProviderResult<Stream>.Failure("not_found", $"no artifact {reference.Id}"));
        return Task.FromResult(ProviderResult<Stream>.Success(File.OpenRead(PathOf(hex))));
    }

    string PathOf(string hex) => Path.Combine(Root, hex[..2], hex);

    static string? Hex(ArtifactRef reference) =>
        reference.Id.StartsWith("sha256:", StringComparison.Ordinal) && reference.Id.Length == 71 && reference.Id[7..].All(Uri.IsHexDigit)
            ? reference.Id[7..]
            : null;
}

/// <summary>
/// Secrets from a JSON file of names and values, outside the repository (the solo profile). A reference is
/// <c>secrets/&lt;name&gt;</c> or the bare name. Values are never logged. <paramref name="fromEnvironment"/> names
/// secrets read from the process environment instead, such as a subscription token an operator exports; only
/// the names listed are read.
/// </summary>
public sealed class FileSecrets(string path, IReadOnlyList<string>? fromEnvironment = null) : ISecretsProvider
{
    public ProviderDescription Describe() => new("secrets", "file", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        Task.FromResult(File.Exists(path)
            ? ProviderResult<Unit>.Success(default)
            : ProviderResult<Unit>.Failure("not_found", $"the secrets file {path} does not exist"));

    public async Task<ProviderResult<string>> ResolveAsync(string reference, CancellationToken cancellationToken)
    {
        var name = reference.StartsWith("secrets/", StringComparison.Ordinal) ? reference["secrets/".Length..] : reference;
        if (fromEnvironment?.Contains(name) == true)
            return Environment.GetEnvironmentVariable(name) is { Length: > 0 } fromEnv
                ? ProviderResult<string>.Success(fromEnv)
                : ProviderResult<string>.Failure("not_found", $"the environment variable {name} is not set");
        if (!File.Exists(path))
            return ProviderResult<string>.Failure("not_found", $"the secrets file {path} does not exist");
        await using var file = File.OpenRead(path);
        var values = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(file, cancellationToken: cancellationToken);
        return values?.TryGetValue(name, out var value) == true
            ? ProviderResult<string>.Success(value)
            : ProviderResult<string>.Failure("not_found", $"no secret named {name}");
    }
}

/// <summary>
/// The record store in SQLite (docs/06 section 3.12; the solo profile): a <see cref="SqlRecordStore"/> with SQLite's dialect.
/// Text orders by SQLite's binary collation, which is ordinal. Times are kept as ISO 8601 text in UTC, which orders as the
/// times do. SQLite has one writer at a time, so the numbers of the changes are in commit order without a lock.
/// </summary>
public sealed class SqliteRecordStore : SqlRecordStore
{
    static readonly SqlDialect Dialect = new()
    {
        JsonType = "TEXT",
        TimeType = "TEXT",
        BooleanType = "INTEGER",
        Identity = "INTEGER PRIMARY KEY AUTOINCREMENT",
        Now = "strftime('%Y-%m-%dT%H:%M:%fZ', 'now')",
        AddColumn = (_, _) => "",
        JsonObject = "json_object",
        JsonArray = "json_group_array",
        Json = body => $"json({body})",
        Field = (body, field) => $"json_extract({body}, '$.{field}')",
        Texts = array => $"SELECT value FROM json_each({array})",
        IsTrue = column => $"{column} = 1",
        Closed = table => $"json_set({table}.body, '$.open', json('false'), '$.updatedAt', json_extract(excluded.body, '$.updatedAt'))",
        Value = value => value is DateTimeOffset at ? at.ToUniversalTime().ToString("O") : value,
    };

    readonly string connectionString;

    public SqliteRecordStore(string path) : base(Dialect)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 30 }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Execute(connection, "PRAGMA journal_mode = WAL");
        foreach (var script in SqlRecordSchema.Scripts(Dialect))
            Execute(connection, script);
        AddStepIdToChanges(connection);
        // Statistics for the tables that have none or have grown (0x10000: all tables, not only those this connection read).
        // Without them SQLite reads a whole organisation in key order rather than use an index and sort.
        Execute(connection, "PRAGMA optimize = 0x10002");
    }

    public override ProviderDescription Describe() => new("record_store", "sqlite", "0.1.0");

    protected override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>A database made before <c>step_changed</c> gains its column; SQLite has no statement adding one only when missing.</summary>
    static void AddStepIdToChanges(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('changes') WHERE name = 'step_id'";
        if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
            return;
        try
        {
            Execute(connection, "ALTER TABLE changes ADD COLUMN step_id TEXT");
        }
        catch (SqliteException e) when (e.Message.Contains("duplicate column name", StringComparison.Ordinal))
        {
            // Another process opening the same old database added it first.
        }
    }
}
