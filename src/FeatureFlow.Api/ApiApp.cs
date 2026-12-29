using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Temporalio.Client;

namespace FeatureFlow.Api;

/// <summary>What the API service uses: providers, configuration and the Temporal client. It keeps no state of its own (docs/02 section 1).</summary>
public sealed record ApiServices(ProviderSet Providers, InstallationConfig Installation, OrganisationConfig Organisation, ITemporalClient Client)
{
    /// <summary>How requests are authenticated, tried in order; the first that knows the credential decides. Empty: the local token.</summary>
    public IReadOnlyList<IAuthenticator> Authenticators { get; init; } = [];

    /// <summary>A caller's people roles in a run's scope (docs/05 section 3.3). Default: the roles the credential carries.</summary>
    public IPeopleRoles PeopleRoles { get; init; } = new CredentialRoles();

    /// <summary>The host's runtimes' readers of stored transcripts (<see cref="Transcripts.Readers"/>). Default: none, so no transcript is read as turns.</summary>
    public IReadOnlyList<Func<string, AgentTurns?>> TranscriptReaders { get; init; } = [];

    /// <summary>How often the change feed reads the record store's changes for <c>GET /events</c> (docs/02 section 7).</summary>
    public TimeSpan EventPoll { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How often <c>GET /events</c> sends a heartbeat (<c>: ping</c>), so idle connections stay open through proxies.</summary>
    public TimeSpan EventHeartbeat { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The clock the change feed's poll and heartbeat run on.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    internal IRecordStoreProvider Records => Providers.Required<IRecordStoreProvider>("record_store");

    internal IArtifactStoreProvider Artifacts => Providers.Required<IArtifactStoreProvider>("artifact_store");
}

/// <summary>
/// The API service (docs/02 sections 1 and 7): start, query, answer and abort, behind authentication. Queries read the
/// record store, never Temporal (docs/02 section 5). An answer is authorised, recorded with the authenticated actor, then
/// delivered as a Temporal Update (docs/04 section 4.1). Handlers are split by area, each file mapping its own routes:
/// runs, decisions, overrides, sessions, inbound events, the console and change events; authentication is in its own file.
/// </summary>
public static partial class ApiApp
{
    /// <summary>Where the OpenAPI document is served, unauthenticated (docs/02 section 7).</summary>
    public const string OpenApiPath = "/openapi.json";

    /// <summary>The OpenAPI security scheme every described route takes: <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
    const string BearerScheme = "bearer";

    public static WebApplication Build(ApiServices services, params string[] urls)
    {
        urls = urls.Length == 0 ? ["http://127.0.0.1:8480"] : urls;
        RefuseUnlessLoopback(services.Installation.ApiAuth, urls);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(urls);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(o => ApiJson.Configure(o.SerializerOptions));
        builder.Services.AddOpenApi(o =>
        {
            o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
            o.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new() { Title = "Feature Flow API", Version = "1", Description = "The engine's API (docs/02 section 7). Generated; see OpenApiTests." };
                document.Servers = [];
                // Every route the document describes takes the bearer token (docs/02 section 7); the document itself, which it
                // does not describe, is served without one.
                document.Components ??= new();
                document.Components.SecuritySchemes = new Dictionary<string, Microsoft.OpenApi.IOpenApiSecurityScheme>
                {
                    [BearerScheme] = new Microsoft.OpenApi.OpenApiSecurityScheme
                    {
                        Type = Microsoft.OpenApi.SecuritySchemeType.Http,
                        Scheme = "bearer",
                        Description = "The installation's API token, or an identity provider's token where the API uses OIDC",
                    },
                };
                document.Security = [new() { [new Microsoft.OpenApi.OpenApiSecuritySchemeReference(BearerScheme, document)] = [] }];
                return Task.CompletedTask;
            });
        });
        EventEndpoints.AddFeed(builder.Services, services);
        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FeatureFlow.Api");
        var access = new RunAccess(services, logger);
        var plans = new PlanReading(services);
        var decisions = new Decisions(services, logger, access, plans);
        var waitReading = new WaitReading(services, plans, decisions);
        var api = new Handlers(services, access);

        app.MapOpenApi(OpenApiPath);
        // The document lists the routes in the order they are mapped.
        new RunEndpoints(services, logger, access, plans, decisions, waitReading).Map(app);
        new ArtifactEndpoints(services, access, plans).Map(app);
        new StepEndpoints(services, access, plans, waitReading).Map(app);
        new ReviewEndpoints(services, access, plans).Map(app);
        new PolicyEndpoints(services, access, plans).Map(app);
        new TreeEndpoints(services, access, plans, waitReading).Map(app);
        new DecisionEndpoints(services, access, plans, decisions).Map(app);
        new FindingEndpoints(services, access, plans).Map(app);
        new OverrideEndpoints(services, access, decisions).Map(app);
        new GrantEndpoints(services, access, decisions).Map(app);
        new SessionEndpoints(services, access, decisions).Map(app);
        new AttentionEndpoints(services, access, waitReading).Map(app);
        new InboundEndpoints(services, logger, access, decisions).Map(app);
        ConsoleEndpoints.Map(app);
        new PlanEndpoints(services, access, plans).Map(app);
        new EventEndpoints(logger, access).Map(app);
        new TemplateEndpoints(services, access).Map(app);
        api.MapRepositories(app);
        return app;
    }

    /// <summary>
    /// Starts the API and returns the addresses it listens on. Under <c>api.auth.mode: none</c> every bound address must be
    /// loopback, not only the configured ones: Kestrel's own configuration (<c>Kestrel__Endpoints__…</c>,
    /// <c>ASPNETCORE_URLS</c>) can bind others. If one is not, the API is stopped and this throws (LOG 457).
    /// </summary>
    public static async Task<IReadOnlyList<string>> StartCheckedAsync(WebApplication app, ApiAuthConfig auth)
    {
        await app.StartAsync();
        var bound = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.ToList();
        try
        {
            RefuseUnlessLoopback(auth, bound);
        }
        catch (StartupRefusal)
        {
            await app.StopAsync();
            throw;
        }

        return bound;
    }

    /// <summary>Under <c>api.auth.mode: none</c>, refuses an API address that is not loopback (<see cref="LoopbackOnly"/>; LOG 457).</summary>
    public static void RefuseUnlessLoopback(ApiAuthConfig auth, IEnumerable<string> urls)
    {
        if (auth.Mode == "none" && LoopbackOnly(urls) is { } refused)
            throw new StartupRefusal($"api.auth.mode is none, so the API must listen only on loopback (localhost, 127.0.0.1 or [::1]), " +
                                     $"but it would listen on '{refused}'. Set FF_API_LISTEN to a loopback address, or use api.auth.mode local_token or oidc.");
    }

    /// <summary>
    /// The first address that is not loopback, or null: loopback is a host of <c>localhost</c> (any case), an IPv4 address
    /// in 127.0.0.0/8 or <c>::1</c>. Everything else is refused, including every-interface forms (<c>0.0.0.0</c>,
    /// <c>[::]</c>, <c>*</c>, <c>+</c>), IPv4-mapped forms such as <c>::ffff:127.0.0.1</c>, Unix sockets and other names.
    /// </summary>
    public static string? LoopbackOnly(IEnumerable<string> urls) => urls.FirstOrDefault(url => !IsLoopback(url));

    static bool IsLoopback(string url)
    {
        string host;
        try
        {
            var address = BindingAddress.Parse(url);
            if (address.IsUnixPipe)
                return false;
            host = address.Host;
        }
        catch (FormatException)
        {
            return false;
        }

        return IsLoopbackHost(host);
    }

    /// <summary>A host name or address, without its port, that is loopback: <c>localhost</c> (any case), 127.0.0.0/8 or <c>::1</c> (bracketed or not).</summary>
    internal static bool IsLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!System.Net.IPAddress.TryParse(host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host, out var ip))
            return false;
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? ip.GetAddressBytes()[0] == 127
            : ip.Equals(System.Net.IPAddress.IPv6Loopback);
    }

    /// <summary>
    /// The approval rule's roles for a wait (docs/05 sections 3.2 to 4), as <see cref="Approval.For"/> finds the rule: the
    /// team's, the organisation's, the declaring library's default, else the engine's, with <c>admin</c> where
    /// an administrator holds one of them (docs/05 section 3.3). An intervention is answered as the <c>recover</c> override instead (LOG 218).
    /// </summary>
    public static IReadOnlyList<string> RolesToAnswer(PolicyConfig policy, IReadOnlyList<DecisionTypeItem> types, WaitRecord wait, TeamConfig? team = null) =>
        PeopleRoles.WithAdmin(Approval.For(wait.DecisionType, policy, team, types, wait.Kind).Rule.Roles, policy);

    /// <summary>Where an inbound route keeps the request as it arrived, for the provider to verify.</summary>
    public const string InboundRequestItem = "ff.inbound_request";

    /// <summary>The first provider instance of any type that is a <typeparamref name="T"/> and matches.</summary>
    public static T? Find<T>(ApiServices services, Func<T, bool> match) where T : class =>
        services.Providers.Types.SelectMany(services.Providers.Instances).Select(i => i.Provider).OfType<T>().FirstOrDefault(match);

    sealed partial class Handlers(ApiServices services, RunAccess access);

    /// <summary>The most a person's reason may be, in UTF-8 bytes (LOG 432).</summary>
    public const int MaxReasonBytes = 4 * 1024;
}
