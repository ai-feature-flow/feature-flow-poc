using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.Jira;

/// <summary>A Jira answer: its status and its body, parsed when JSON.</summary>
public sealed record JiraResponse(int Code, string Text)
{
    public JsonNode? Json => Text.Length == 0 ? null : JsonNode.Parse(Text);

    /// <summary>Throws unless the answer is <paramref name="code"/>, the success Jira documents for <paramref name="what"/>.</summary>
    public void Expect(int code, string what)
    {
        if (Code != code)
            throw Unexpected(what);
    }

    public ProviderException Unexpected(string what) =>
        ProviderCall.Failure("unexpected_response", $"Jira answered {Code} to {what}, which is not a documented success");
}

/// <summary>
/// The Jira Cloud REST client (v3). The credential is a secret reference resolved by the secrets provider, holding
/// <c>&lt;account email&gt;:&lt;API token&gt;</c> for basic authentication; it is cached, and resolved again for the one
/// retry a configuration fault (401, 403) gets after <see cref="FreshCredentialDelay"/>. An error status is thrown as
/// its reason, for the tracker's public method to return; each tracker method maps the success statuses Jira documents
/// and treats any other as <c>unexpected_response</c>. The credential is never put in a message.
/// </summary>
public sealed class JiraApi(Func<CancellationToken, Task<ProviderResult<string>>> credential, string baseUrl, HttpMessageHandler? handler = null)
{
    static readonly HttpMessageHandler Shared = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false };

    readonly HttpClient http = new(handler ?? Shared, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
    string? cached;

    public string BaseUrl { get; } = baseUrl.TrimEnd('/');

    /// <summary>What a person is told to check when Jira refuses the credential.</summary>
    public const string FaultHint = "Check the Jira instance's secret (<account email>:<API token>) and that account's permissions in the project";

    /// <summary>The wait before the fresh-credential retry. Tests shorten it.</summary>
    public TimeSpan FreshCredentialDelay { get; init; } = ProviderError.FreshCredentialDelay;

    public Task<JiraResponse> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken) =>
        ProviderCall.WithFreshCredentialAsync(fresh => SendOnceAsync(method, path, body, fresh, cancellationToken), FreshCredentialDelay, FaultHint,
            cancellationToken);

    async Task<string> AuthorizationAsync(bool fresh, CancellationToken cancellationToken)
    {
        if (!fresh && cached is not null)
            return cached;
        var resolved = await credential(cancellationToken);
        if (!resolved.Ok)
            throw ProviderCall.Failure("unauthenticated", $"the Jira credential does not resolve: {resolved.Error!.Reason}");
        if (resolved.Value!.IndexOf(':', StringComparison.Ordinal) <= 0)
            throw ProviderCall.Failure("unauthenticated", "the Jira secret must hold <account email>:<API token>");
        return cached = Convert.ToBase64String(Encoding.UTF8.GetBytes(resolved.Value));
    }

    async Task<JiraResponse> SendOnceAsync(HttpMethod method, string path, object? body, bool fresh, CancellationToken cancellationToken)
    {
        var authorization = await AuthorizationAsync(fresh, cancellationToken);
        // The credential is only ever sent to the configured site: a path is always relative to it.
        if (!path.StartsWith('/'))
            throw new ArgumentException($"{path} is not a path on {BaseUrl}", nameof(path));
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", authorization);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("feature-flow", "0.1.0"));
        if (body is not null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await ProviderHttp.CallAsync(async () =>
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            return (int)response.StatusCode < 400
                ? new JiraResponse((int)response.StatusCode, text)
                : throw new ProviderException(Classify(response, text, method, path));
        }, unreachable: "Jira cannot be reached: ", timeout: $"Jira did not answer {method} {Strip(path)} in time", cancellationToken);
    }

    /// <summary>
    /// An error status as its provider error reason. Jira's error messages are kept (they name the fault, never a
    /// credential); the request body is not quoted.
    /// </summary>
    static ProviderError Classify(HttpResponseMessage response, string text, HttpMethod method, string path)
    {
        var messages = new List<string>();
        try
        {
            if (JsonNode.Parse(text) is JsonObject json)
            {
                messages.AddRange((json["errorMessages"] as JsonArray ?? []).Select(m => m?.GetValue<string>() ?? "").Where(m => m.Length > 0));
                if (json["errors"] is JsonObject errors)
                    messages.AddRange(errors.Select(e => $"{e.Key}: {e.Value}"));
            }
        }
        catch (JsonException)
        {
        }

        var code = (int)response.StatusCode;
        var what = $"Jira answered {code} to {method} {Strip(path)}{(messages.Count > 0 ? ": " + string.Join("; ", messages) : "")}";
        return new ProviderError(ProviderHttp.ReasonOf(response.StatusCode), what, code == 429 ? response.Headers.RetryAfter?.Delta : null);
    }

    static string Strip(string path) => path.Split('?')[0];
}
