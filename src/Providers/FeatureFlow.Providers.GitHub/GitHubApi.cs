using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.GitHub;

/// <summary>A GitHub answer: its status, its body (as sent, as text, and parsed when JSON), and where a redirect points.</summary>
public sealed record GitHubResponse(HttpStatusCode Status, byte[] Body, Uri? Location)
{
    public int Code => (int)Status;

    public string Text => Encoding.UTF8.GetString(Body);

    public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);

    /// <summary>Throws unless the answer is <paramref name="code"/>, the success GitHub documents for <paramref name="what"/>.</summary>
    public void Expect(int code, string what)
    {
        if (Code != code)
            throw Unexpected(what);
    }

    public ProviderException Unexpected(string what) =>
        ProviderCall.Failure("unexpected_response", $"GitHub answered {Code} to {what}, which is not a documented success");
}

/// <summary>
/// The REST and GraphQL client the GitHub code host and Actions providers share. One pooled connection handler for
/// the process (DR18: connections are reused; DR20: the platform trust store). Tokens come from the credential broker
/// only, scoped to one repository and the permissions the caller names, and are cached until five minutes before
/// they end. An error status is thrown as its reason (docs/06 section 1.1), for the provider's public method to return; each
/// provider method maps the success statuses it documents and treats any other as <c>unexpected_response</c>.
/// </summary>
public sealed class GitHubApi(Func<ICredentialBroker?> broker, HttpMessageHandler? handler = null, string apiBase = "https://api.github.com")
{
    static readonly HttpMessageHandler Shared = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false };

    readonly HttpClient http = new(handler ?? Shared, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };

    // docs/06 section 1.2: an artifact get may take 5 minutes.
    readonly HttpClient downloads = new(handler ?? Shared, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) };
    readonly Dictionary<string, Credential> tokens = [];
    readonly SemaphoreSlim gate = new(1, 1);

    public string ApiBase { get; } = apiBase.TrimEnd('/');

    public ICredentialBroker? Broker => broker();

    /// <summary>What a person is told to check when GitHub refuses the engine's credential (docs/06 section 1.1, LOG 451).</summary>
    public const string FaultHint = "Check the installation's credential broker: the GitHub App's key, installation and permissions";

    public async Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        (await ProviderCall.RunAsync(async () => (await RequiredBroker().CheckAsync(cancellationToken)).Unwrap())).WithFaultHint(FaultHint);

    ICredentialBroker RequiredBroker() => broker()
        ?? throw new ProviderException(new ProviderError("unauthenticated", "no credential broker is configured for GitHub", Hint: FaultHint));

    /// <summary>A token for the scope, from the cache unless <paramref name="fresh"/>: a refused token is replaced, not reused.</summary>
    async Task<string> TokenAsync(RepoRef repo, IReadOnlyDictionary<string, string> permissions, bool fresh, CancellationToken cancellationToken)
    {
        var scope = new CredentialScope([repo.FullName], permissions);
        var cacheKey = scope.ToString();
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!fresh && tokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5))
                return cached.Secret;
            var issued = (await RequiredBroker().IssueAsync(Actor.Engine, "github", scope, TimeSpan.FromHours(1), cancellationToken)).Unwrap();
            tokens[cacheKey] = issued;
            return issued.Secret;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Sends a request for <paramref name="repo"/> with a token holding <paramref name="permissions"/>. Error statuses
    /// are thrown as their classified error; every other status, success or redirect, comes back as the response. A
    /// configuration fault (401, or a 403 that is not a missing permission) is retried once, after
    /// <see cref="FreshTokenDelay"/>, with a freshly issued token, then thrown for the engine to stop for a person
    /// (docs/06 section 1.1).
    /// </summary>
    public async Task<GitHubResponse> SendAsync(RepoRef repo, IReadOnlyDictionary<string, string> permissions, HttpMethod method, string path,
        object? body, CancellationToken cancellationToken, string accept = "application/vnd.github+json")
    {
        // Without a broker there is no fresh token to retry with.
        RequiredBroker();
        return await ProviderCall.WithFreshCredentialAsync(fresh => SendOnceAsync(repo, permissions, method, path, body, fresh, accept, cancellationToken),
            FreshTokenDelay, FaultHint, cancellationToken);
    }

    /// <summary>The wait before the fresh-token retry. Tests shorten it.</summary>
    public TimeSpan FreshTokenDelay { get; init; } = ProviderError.FreshCredentialDelay;

    async Task<GitHubResponse> SendOnceAsync(RepoRef repo, IReadOnlyDictionary<string, string> permissions, HttpMethod method, string path,
        object? body, bool fresh, string accept, CancellationToken cancellationToken)
    {
        var token = await TokenAsync(repo, permissions, fresh, cancellationToken);
        // The token is only ever sent to the API (review finding 9): an absolute URL elsewhere is a programming error.
        if (!path.StartsWith('/') && !path.StartsWith(ApiBase + "/", StringComparison.Ordinal))
            throw new ArgumentException($"{path} is not under {ApiBase}", nameof(path));
        using var request = new HttpRequestMessage(method, path.StartsWith(ApiBase + "/", StringComparison.Ordinal) ? path : ApiBase + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("feature-flow", "0.1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await ProviderHttp.CallAsync(async () =>
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var answer = new GitHubResponse(response.StatusCode, await response.Content.ReadAsByteArrayAsync(cancellationToken), response.Headers.Location);
            return answer.Code < 400 ? answer : throw new ProviderException(Classify(response, answer.Text, method, path));
        }, unreachable: "GitHub cannot be reached: ", timeout: $"GitHub did not answer {method} {path} in time", cancellationToken);
    }

    /// <summary>
    /// Downloads what a redirect points to (logs and artifacts live in blob storage), without GitHub's token, streamed
    /// into a temporary file that is deleted when the stream is disposed. More than <paramref name="maxBytes"/> is
    /// refused with <c>validation_failed</c> (review finding 6).
    /// </summary>
    public async Task<Stream> DownloadAsync(Uri location, long maxBytes, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ff-download-{Guid.NewGuid():N}");
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ProviderCall.Failure("internal_error", $"the worker cannot write a temporary file: {e.Message}");
        }

        try
        {
            return await ProviderHttp.CallAsync(async () =>
            {
                using var response = await downloads.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw ProviderCall.Failure((int)response.StatusCode >= 500 ? "server_error" : "not_found", $"the download answered {(int)response.StatusCode}");
                if (response.Content.Headers.ContentLength > maxBytes || !await CopyCappedAsync(await response.Content.ReadAsStreamAsync(cancellationToken), file, maxBytes, cancellationToken))
                    throw ProviderCall.Failure("validation_failed", $"the download is larger than {maxBytes} bytes");
                file.Position = 0;
                return file;
            }, unreachable: "the download cannot be reached: ", timeout: "the download did not answer in time", cancellationToken);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>Copies at most <paramref name="maxBytes"/>; false when the source holds more.</summary>
    public static async Task<bool> CopyCappedAsync(Stream source, Stream target, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
                return false;
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return true;
    }

    /// <summary>Every page of a list, following <c>Link: rel="next"</c>, up to <paramref name="maxPages"/>. <paramref name="items"/> picks the list out of a page.</summary>
    public async Task<List<JsonNode>> ListAsync(RepoRef repo, IReadOnlyDictionary<string, string> permissions, string path,
        Func<JsonNode, JsonArray?> items, CancellationToken cancellationToken, int maxPages = 10)
    {
        var all = new List<JsonNode>();
        var page = 1;
        var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        while (true)
        {
            var response = await SendAsync(repo, permissions, HttpMethod.Get, $"{path}{separator}per_page=100&page={page}", null, cancellationToken);
            response.Expect(200, $"GET {path}");
            var list = items(response.Json!) ?? [];
            all.AddRange(list.Where(i => i is not null)!);
            if (list.Count < 100 || page >= maxPages)
                return all;
            page++;
        }
    }

    /// <summary>A GraphQL request. GraphQL reports errors in a 200's body; they are classified by their type.</summary>
    public async Task<JsonNode> GraphQlAsync(RepoRef repo, IReadOnlyDictionary<string, string> permissions, string query, object variables,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync(repo, permissions, HttpMethod.Post, "/graphql", new { query, variables }, cancellationToken);
        response.Expect(200, "POST /graphql");
        var json = response.Json!;
        if (json["errors"] is JsonArray { Count: > 0 } errors)
        {
            var type = errors[0]?["type"]?.GetValue<string>();
            var message = errors[0]?["message"]?.GetValue<string>() ?? "GraphQL error";
            var reason = type switch
            {
                "NOT_FOUND" => "not_found",
                "FORBIDDEN" => "forbidden",
                "RATE_LIMITED" => "rate_limited",
                _ when message.Contains("conflict", StringComparison.OrdinalIgnoreCase) => "conflict",
                _ => "validation_failed",
            };
            throw ProviderCall.Failure(reason, $"GitHub refused the request: {message}");
        }

        return json["data"]!;
    }

    /// <summary>docs/06 section 1.1. GitHub's message is kept (it names the fault, never a credential); the request body is not quoted.</summary>
    static ProviderError Classify(HttpResponseMessage response, string text, HttpMethod method, string path)
    {
        var message = "";
        try
        {
            message = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? "";
        }
        catch (JsonException)
        {
        }

        var what = $"GitHub answered {(int)response.StatusCode} to {method} {Strip(path)}{(message.Length > 0 ? ": " + message : "")}";
        var retryAfter = response.Headers.RetryAfter?.Delta;
        var rateLimited = response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0"
                          || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        return (int)response.StatusCode switch
        {
            403 or 429 when rateLimited || (int)response.StatusCode == 429 => new ProviderError("rate_limited", what, retryAfter ?? ResetDelay(response)),
            // The App's installation lacks a permission: a configuration fault for a person, never retried (review finding 3).
            403 when message.Contains("Resource not accessible by", StringComparison.Ordinal) =>
                new ProviderError("rejected", $"configuration fault: the GitHub App has no permission for this. {what}"),
            410 => new ProviderError("not_found", what),
            _ => new ProviderError(ProviderHttp.ReasonOf(response.StatusCode), what),
        };
    }

    static TimeSpan? ResetDelay(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-ratelimit-reset", out var reset) && long.TryParse(reset.FirstOrDefault(), out var epoch)
            ? TimeSpan.FromSeconds(Math.Max(1, epoch - DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            : null;

    static string Strip(string path) => path.Split('?')[0];

    public static string Escape(string segment) => Uri.EscapeDataString(segment);

    /// <summary>A path whose segments are escaped one by one, so a branch or file name keeps its slashes.</summary>
    public static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public static string Sha256(byte[] content) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>The permissions the code host provider asks for.</summary>
    public static readonly IReadOnlyDictionary<string, string> CodeHostPermissions = new Dictionary<string, string>
    {
        ["contents"] = "write",
        ["pull_requests"] = "write",
        ["checks"] = "read",
        ["actions"] = "read",
    };

    /// <summary>The permissions the code host provider's reads ask for (review finding 8): nothing it reads needs write.</summary>
    public static readonly IReadOnlyDictionary<string, string> CodeHostReadPermissions = new Dictionary<string, string>
    {
        ["contents"] = "read",
        ["pull_requests"] = "read",
        ["checks"] = "read",
        ["actions"] = "read",
    };

    /// <summary>A full commit SHA: what the providers accept as a revision before putting it into a URL (review finding 9).</summary>
    public static bool IsRevision(string value) => value.Length == 40 && value.All(Uri.IsHexDigit);

    /// <summary>The permissions the Actions provider asks for: dispatching needs <c>actions: write</c>; the trigger tag needs <c>contents: write</c>.</summary>
    public static readonly IReadOnlyDictionary<string, string> CiPermissions = new Dictionary<string, string>
    {
        ["contents"] = "write",
        ["actions"] = "write",
    };
}
