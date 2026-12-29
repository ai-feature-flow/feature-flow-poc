using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.GitHub;

/// <summary>
/// The GitHub App credential broker. The App's private key is read through the secrets provider or from a key file
/// outside the repository; it is minted into a short JWT and exchanged for an installation token scoped to the
/// requested repositories and permissions, for at most an hour.
/// <para>
/// It refuses, never narrows: a request for a repository it may not grant, a permission above the actor's
/// ceiling, or a lifetime over an hour is refused before any call to GitHub, as a work error (<c>rejected</c>),
/// so it is never retried. The engine may
/// read and write contents and pull requests, and dispatch workflows (actions); an agent step may only read contents.
/// No actor is ever granted <c>administration</c>, so no credential can change branch protection.
/// </para>
/// </summary>
public sealed class AppCredentialBroker(
    string appId,
    string installationId,
    Func<CancellationToken, Task<ProviderResult<string>>> privateKey,
    IReadOnlyList<string> repositories,
    HttpMessageHandler? handler = null,
    string apiBase = "https://api.github.com",
    Func<DateTimeOffset>? clock = null) : ICredentialBroker
{
    public const string TargetSystem = "github";

    public static readonly TimeSpan MaxTtl = TimeSpan.FromHours(1);

    /// <summary>The highest access each actor kind may hold, by permission. Anything not listed is never granted.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Ceilings =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
    {
        ["engine"] = new Dictionary<string, string>
        {
            ["contents"] = "write", ["pull_requests"] = "write", ["metadata"] = "read", ["checks"] = "read", ["actions"] = "write",
            // The tracker. Agents get no issues access at all.
            ["issues"] = "write",
        },
        ["agent"] = new Dictionary<string, string> { ["contents"] = "read", ["metadata"] = "read" },
    };

    // The default handler validates against the platform's trust store, so networks with TLS inspection work.
    readonly HttpClient http = new(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(15) };
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public ProviderDescription Describe() => new("credential_broker", "github_app", "0.1.0");

    public async Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        (await ProviderCall.RunAsync(async () => { await SendAsync(HttpMethod.Get, "/app", await JwtAsync(cancellationToken), null, cancellationToken); }))
        .WithFaultHint(GitHubApi.FaultHint);

    /// <summary>The reason a request is refused, or null when it may be granted as asked.</summary>
    public string? Refusal(Actor actor, string targetSystem, CredentialScope scope, TimeSpan ttl)
    {
        if (!string.Equals(targetSystem, TargetSystem, StringComparison.OrdinalIgnoreCase))
            return $"this broker grants {TargetSystem} credentials, not {targetSystem}";
        if (ttl <= TimeSpan.Zero || ttl > MaxTtl)
            return $"a lifetime of {ttl.TotalMinutes:F0} minutes cannot be granted; at most {MaxTtl.TotalMinutes:F0}";
        if (scope.Repositories.Count == 0)
            return "a credential must name its repositories";
        if (scope.Repositories.FirstOrDefault(r => !repositories.Contains(r, StringComparer.OrdinalIgnoreCase)) is { } other)
            return $"{other} is not a repository this broker may grant";
        if (!Ceilings.TryGetValue(actor.Kind, out var ceiling))
            return $"no credential is granted to a {actor.Kind}";
        foreach (var (permission, access) in scope.Permissions)
            if (!ceiling.TryGetValue(permission, out var allowed) || Level(access) > Level(allowed))
                return $"{permission}:{access} cannot be granted to a {actor.Kind}";
        return null;
    }

    static int Level(string access) => access switch { "read" => 1, "write" => 2, _ => 3 };

    public async Task<ProviderResult<Credential>> IssueAsync(Actor actor, string targetSystem, CredentialScope scope, TimeSpan ttl,
        CancellationToken cancellationToken) =>
        (await ProviderCall.RunAsync(() => IssueOnceAsync(actor, targetSystem, scope, ttl, cancellationToken))).WithFaultHint(GitHubApi.FaultHint);

    async Task<Credential> IssueOnceAsync(Actor actor, string targetSystem, CredentialScope scope, TimeSpan ttl, CancellationToken cancellationToken)
    {
        if (Refusal(actor, targetSystem, scope, ttl) is { } refusal)
            throw ProviderCall.Failure("rejected", refusal);
        var jwt = await JwtAsync(cancellationToken);
        var permissions = scope.Permissions.ToDictionary(p => p.Key, p => p.Value);
        permissions.TryAdd("metadata", "read");
        var body = JsonSerializer.Serialize(new
        {
            repositories = scope.Repositories.Select(r => r[(r.IndexOf('/') + 1)..]).ToArray(),
            permissions,
        });
        var response = await SendAsync(HttpMethod.Post, $"/app/installations/{Uri.EscapeDataString(installationId)}/access_tokens", jwt, body,
            cancellationToken);
        using var json = JsonDocument.Parse(response);
        if (!json.RootElement.TryGetProperty("token", out var token) || !json.RootElement.TryGetProperty("expires_at", out var expires))
            throw ProviderCall.Failure("unexpected_response", "GitHub's token response has no token or expiry");
        var expiresAt = DateTimeOffset.Parse(expires.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var limit = now() + ttl;
        return new Credential(TargetSystem, scope, token.GetString()!, expiresAt < limit ? expiresAt : limit, actor);
    }

    async Task<string> JwtAsync(CancellationToken cancellationToken)
    {
        var key = (await privateKey(cancellationToken)).Unwrap();
        try
        {
            return AppJwt.Mint(appId, key, now());
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            throw ProviderCall.Failure("unauthenticated", "the GitHub App key does not read: " + e.GetType().Name);
        }
    }

    async Task<string> SendAsync(HttpMethod method, string path, string jwt, string? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, apiBase.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("feature-flow", "0.1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await ProviderHttp.CallAsync(async () =>
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return response.IsSuccessStatusCode ? text : throw new ProviderException(Map(response.StatusCode, response.Headers.RetryAfter?.Delta));
        }, unreachable: "", timeout: "GitHub did not answer in time", cancellationToken);
    }

    /// <summary>An error status as its provider error reason. The response body is not quoted: it can echo request content.</summary>
    static ProviderError Map(HttpStatusCode status, TimeSpan? retryAfter) => (int)status switch
    {
        401 => new ProviderError("unauthenticated", "GitHub refused the App's credentials"),
        403 => new ProviderError("forbidden", "GitHub refused the request"),
        404 => new ProviderError("not_found", "GitHub has no such App installation"),
        422 or 400 => new ProviderError("validation_failed", "GitHub refused the token request as invalid"),
        429 => new ProviderError("rate_limited", "GitHub rate limit", retryAfter),
        >= 500 => new ProviderError("server_error", $"GitHub answered {(int)status}"),
        _ => new ProviderError("unexpected_response", $"GitHub answered {(int)status}"),
    };
}
