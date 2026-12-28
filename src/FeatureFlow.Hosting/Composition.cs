using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FeatureFlow.Api;
using FeatureFlow.Engine;
using FeatureFlow.Engine.Agent;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Worker;

namespace FeatureFlow.Hosting;

/// <summary>The installation and organisation files, read and checked (docs/07 section 7, startup).</summary>
public sealed record FeatureFlowConfiguration(InstallationConfig Installation, OrganisationConfig Organisation)
{
    /// <summary>
    /// Tests only: the model proxies' HTTP handler, so an integration test can trust its stand-in's certificate for
    /// <c>auth: github</c>, which needs an https upstream. Not configurable: production validates the upstream with the
    /// platform's trust store (DR20).
    /// </summary>
    internal HttpMessageHandler? ModelProxyHandlerForTests { get; init; }

    public static FeatureFlowConfiguration Load(string installationPath, string organisationPath)
    {
        var d = new DiagnosticBag();
        var installation = ConfigurationReader.ReadInstallation(Read(installationPath), Path.GetFullPath(installationPath), d);
        var organisation = ConfigurationReader.ReadOrganisation(Read(organisationPath), Path.GetFullPath(organisationPath), d);
        if (installation is not null && organisation is not null)
            StartupChecks.Check(installation, organisation, d);
        if (installation is null || organisation is null || d.HasErrors)
            throw new StartupRefusal("the configuration does not validate:\n" + string.Join("\n", d.Where(x => x.Blocks)));
        return new FeatureFlowConfiguration(installation, organisation);
    }

    static string Read(string path) =>
        File.Exists(path) ? File.ReadAllText(path) : throw new StartupRefusal($"there is no configuration file {Path.GetFullPath(path)}");
}

/// <summary>
/// Composition (docs/06 section 4): selects and creates each configured provider instance from the factories a
/// host registers, by type and kind. An instance whose kind no factory provides, or with a setting its factory
/// does not take, is a configuration error. Each instance is wrapped by the engine's decorator (<see cref="ProviderCalls"/>).
/// </summary>
public static class ProviderComposer
{
    public static ProviderSet Compose(InstallationConfig installation, IEnumerable<ProviderFactory> factories)
    {
        var byKind = factories.ToDictionary(f => (f.Type, f.Kind));
        var baseDirectory = Path.GetDirectoryName(installation.Location) ?? ".";
        var instances = new Dictionary<string, IReadOnlyDictionary<string, IProvider>>(StringComparer.Ordinal);
        var defaults = installation.Providers.Where(p => p.Value.Default is not null).ToDictionary(p => p.Key, p => p.Value.Default!);
        var dryRun = installation.Providers.Where(p => p.Value.DryRun is not null).ToDictionary(p => p.Key, p => p.Value.DryRun!);
        ProviderSet? set = null;
        var errors = new List<string>();
        var worker = installation.AgentWorker ?? AgentWorkerConfig.None;
        var reach = worker.Urls.Append(worker.ModelBaseUrl).OfType<string>().Select(u => new Uri(u)).ToList();
        foreach (var (type, config) in installation.Providers)
        {
            var named = new Dictionary<string, IProvider>(StringComparer.Ordinal);
            foreach (var (name, instance) in config.Instances)
            {
                if (!byKind.TryGetValue((type, instance.Kind), out var factory))
                {
                    errors.Add($"providers.{type}.instances.{name}: no {type} provider of kind '{instance.Kind}' is in this host");
                    continue;
                }

                foreach (var key in instance.Settings.Keys.Where(k => !factory.Settings.Contains(k)))
                    errors.Add($"providers.{type}.instances.{name}: unknown setting '{key}'");
                if (factory.DevelopmentOnly && !installation.Development)
                {
                    errors.Add($"providers.{type}.instances.{name}: the {instance.Kind} provider is for development only; set development: true");
                    continue;
                }

                if (type == "agent_runtime" && FeatureFlowHost.ModelAccessProblem(name, instance) is { } problem)
                {
                    errors.Add(problem);
                    continue;
                }

                named[name] = ProviderCalls.Decorate(type, name,
                    factory.Create(new ProviderContext(instance, baseDirectory, t => set?.ForRun(t, false)) { SandboxReach = reach }));
            }

            instances[type] = named;
        }

        if (errors.Count > 0)
            throw new StartupRefusal("the providers do not compose:\n" + string.Join("\n", errors));
        set = new ProviderSet(instances, defaults, dryRun);
        return set;
    }

    /// <summary>
    /// What a host logs once after composition: a tracker instance with statuses to map and no <c>status_map</c>
    /// passes each status as its own name, and a run already started is not checked again (docs/06 section 3.6).
    /// </summary>
    public static IEnumerable<string> Warnings(ProviderSet providers) =>
        providers.Instances("tracker").Where(i => i.Provider is ITrackerProvider { MappedStatuses.Count: 0 }).Select(i =>
            $"providers.tracker.instances.{i.Name} has no status_map: a status a run moves an issue to is passed to the tracker as its own name, and a run started before is not checked again at run start (docs/06 section 3.6)");
}

/// <summary>A running engine in one process: any of the orchestration worker, the agent worker and the API, as a host chooses.</summary>
public sealed class FeatureFlowHost : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly List<Task> workers = [];
    WebApplication? api;
    WebApplication? agentEndpoint;
    OpenTelemetry.Trace.TracerProvider? tracing;

    FeatureFlowHost(FeatureFlowConfiguration configuration, ProviderSet providers, ITemporalClient client)
    {
        Configuration = configuration;
        Providers = providers;
        Client = client;
    }

    public FeatureFlowConfiguration Configuration { get; }
    public ProviderSet Providers { get; }
    public ITemporalClient Client { get; }

    /// <summary>The API's address once started, such as <c>http://127.0.0.1:53211</c>.</summary>
    public string? ApiAddress { get; private set; }

    public static async Task<FeatureFlowHost> StartAsync(FeatureFlowConfiguration configuration, IEnumerable<ProviderFactory> factories,
        bool orchestrationWorker, bool agentWorker, string? apiUrl)
    {
        // Before providers or Temporal, so a refused address does not wait on them (LOG 457).
        if (apiUrl is not null)
            ApiApp.RefuseUnlessLoopback(configuration.Installation.ApiAuth, [apiUrl]);
        var providers = ProviderComposer.Compose(configuration.Installation, factories);
        foreach (var type in providers.Types)
            if (providers.ForRun(type, false) is { } provider && await provider.CheckAsync(CancellationToken.None) is { Ok: false } failed)
                throw new StartupRefusal($"the {type} provider is not usable: {failed.Error!.Message}");
        await StartupChecks.CheckSecretsAsync(configuration.Installation, providers, CancellationToken.None);
        var client = await TemporalConnection.ConnectAsync(configuration.Installation, providers);
        var startup = client.Options.LoggerFactory.CreateLogger<FeatureFlowHost>();
        foreach (var warning in ProviderComposer.Warnings(providers))
            startup.LogWarning("{Warning}", warning);
        var host = new FeatureFlowHost(configuration, providers, client) { tracing = Tracing.Start(configuration.Installation.OtlpEndpoint) };
        var services = new EngineServices(providers, configuration.Installation, configuration.Organisation);
        var activities = new RunActivities(services, client);
        var queue = configuration.Installation.TaskQueue;
        if (orchestrationWorker)
        {
            host.Run(new TemporalWorker(client, new TemporalWorkerOptions(queue).AddWorkflow<RunWorkflow>().AddWorkflow<NotifyWorkflow>().AddAllActivities(activities)));
            // Stuck-run detection (docs/02 section 8) runs beside the orchestration worker; it only records and notifies.
            host.workers.Add(new StuckRuns(services, client, client.Options.LoggerFactory.CreateLogger<StuckRuns>()).RunAsync(host.stop.Token));
        }
        if (agentWorker)
            await host.StartAgentWorkerAsync(configuration, providers, client, queue);
        if (apiUrl is not null)
        {
            host.api = ApiApp.Build(new ApiServices(providers, configuration.Installation, configuration.Organisation, client)
            {
                Authenticators = ApiAuthentication.For(configuration.Installation.ApiAuth),
                PeopleRoles = new OrganisationRoles(configuration.Organisation),
                TranscriptReaders = Transcripts.Readers(factories),
            }, apiUrl);
            try
            {
                host.ApiAddress = (await ApiApp.StartCheckedAsync(host.api, configuration.Installation.ApiAuth))[0];
            }
            catch (StartupRefusal)
            {
                await host.DisposeAsync();
                throw;
            }
        }

        return host;
    }

    /// <summary>
    /// The agent worker (docs/02 section 1): the agent step's activity on the agent queue and, when the installation
    /// sets <c>agent_worker.listen</c>, the endpoint sandboxes call: hooks, engine tools and the model proxy (LOG 68).
    /// </summary>
    async Task StartAgentWorkerAsync(FeatureFlowConfiguration configuration, ProviderSet providers, ITemporalClient client, string queue)
    {
        var settings = configuration.Installation.AgentWorker ?? AgentWorkerConfig.None;
        var secrets = providers.ForRun("secrets", false) as ISecretsProvider;
        var key = settings.TokenKeyRef is { } reference
            ? (await (secrets ?? throw new StartupRefusal("agent_worker.token_key_ref needs a secrets provider")).ResolveAsync(reference, CancellationToken.None)).Unwrap()
            : Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokens = StepTokens.FromSecret(key);
        var options = new AgentWorkerOptions(settings.Urls, settings.ModelBaseUrl ?? (settings.Urls.FirstOrDefault()?.TrimEnd('/') + "/model"), settings.CommitInterval,
            settings.SandboxClient);
        Run(new TemporalWorker(client, new TemporalWorkerOptions(TaskQueues.Agent(queue)).AddAllActivities(new AgentActivities(providers, tokens, options))));
        if (settings.Listen is not { } listen)
            return;
        var services = new AgentEndpointServices(tokens, providers.Required<IRecordStoreProvider>("record_store"), new TemporalRunSignals(client),
            ModelProxies(configuration.Installation, secrets, configuration.ModelProxyHandlerForTests), name => providers.Instance("agent_runtime", name) as IAgentHooks);
        agentEndpoint = AgentEndpoint.Build(services, listen);
        await agentEndpoint.StartAsync();
        AgentEndpointAddress = agentEndpoint.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    /// <summary>
    /// The model proxy of each agent runtime instance, from its own <c>model_access</c> (docs/07 section 2; LOG 446):
    /// <c>key_ref</c> names the credential, <c>upstream</c> the model's API (default the Anthropic API), <c>auth</c> how it
    /// is sent: <c>api_key</c> (the default), <c>oauth</c> for a subscription token, or <c>github</c> for a GitHub token to
    /// the Copilot API (LOG 496). A step's token names its instance, whose proxy alone serves it. <paramref name="handler"/>
    /// is for tests; by default each proxy validates its upstream with the platform's trust store.
    /// </summary>
    public static IReadOnlyDictionary<string, ModelProxy> ModelProxies(InstallationConfig installation, ISecretsProvider? secrets, HttpMessageHandler? handler = null)
    {
        var proxies = new Dictionary<string, ModelProxy>(StringComparer.Ordinal);
        if (!installation.Providers.TryGetValue("agent_runtime", out var runtimes))
            return proxies;
        foreach (var (name, instance) in runtimes.Instances)
        {
            if (instance.Settings["model_access"] is not YMap access || access["mode"].ScalarText() != "proxy")
                continue;
            var keyRef = access["key_ref"].ScalarText();
            var upstream = new Uri((access["upstream"].ScalarText() ?? "https://api.anthropic.com").TrimEnd('/') + "/");
            proxies[name] = new ModelProxy(new ModelProxyOptions(upstream, access["auth"].ScalarText() ?? "api_key", async ct =>
                keyRef is null || secrets is null ? null : (await secrets.ResolveAsync(keyRef, ct)) is { Ok: true } found ? found.Value : null), handler);
        }

        return proxies;
    }

    /// <summary>
    /// What is wrong with an agent runtime instance's proxy <c>model_access</c>, refused at composition: an <c>auth</c>
    /// the proxy does not know, or <c>auth: github</c> without an https <c>upstream</c>, since the default upstream is the
    /// Anthropic API and the GitHub token would go there (LOG 496).
    /// </summary>
    public static string? ModelAccessProblem(string name, ProviderInstanceConfig instance)
    {
        if (instance.Settings["model_access"] is not YMap access || access["mode"].ScalarText() != "proxy")
            return null;
        var auth = access["auth"].ScalarText() ?? "api_key";
        if (!ModelProxy.Auths.Contains(auth))
            return $"providers.agent_runtime.instances.{name}: model_access.auth '{auth}' is not one of {string.Join(", ", ModelProxy.Auths)}";
        return auth == "github" && !(Uri.TryCreate(access["upstream"].ScalarText(), UriKind.Absolute, out var upstream) && upstream.Scheme == Uri.UriSchemeHttps)
            ? $"providers.agent_runtime.instances.{name}: model_access.auth github needs an https upstream, the account's Copilot API"
            : null;
    }

    /// <summary>The agent endpoint's address once started, when the installation configures one.</summary>
    public string? AgentEndpointAddress { get; private set; }

    void Run(TemporalWorker worker) => workers.Add(Task.Run(async () =>
    {
        using (worker)
            await worker.ExecuteAsync(stop.Token);
    }));

    /// <summary>
    /// Runs until cancelled, or until a worker ends by itself, which it does only by failing. Returns that failure, which
    /// disposal then does not throw again, or null when cancelled.
    /// </summary>
    public async Task<Exception?> WaitAsync(CancellationToken cancellationToken)
    {
        var ended = await Task.WhenAny([Task.Delay(Timeout.Infinite, cancellationToken), .. workers]);
        if (cancellationToken.IsCancellationRequested)
            return null;
        workers.Remove(ended);
        return ended.Exception?.InnerException ?? new InvalidOperationException("it ended without an error");
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        if (api is not null)
            await api.DisposeAsync();
        if (agentEndpoint is not null)
            await agentEndpoint.DisposeAsync();
        try
        {
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException)
        {
        }

        tracing?.Dispose();
    }
}

/// <summary>Command-line arguments the three hosts share: the two configuration files.</summary>
public static class HostArguments
{
    public static (string Installation, string Organisation) Files(string[] args)
    {
        string? installation = Environment.GetEnvironmentVariable("FF_INSTALLATION"), organisation = Environment.GetEnvironmentVariable("FF_ORGANISATION");
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--installation")
                installation = args[++i];
            else if (args[i] == "--organisation")
                organisation = args[++i];
        }

        return (installation ?? throw new StartupRefusal("--installation <file> or FF_INSTALLATION is required"),
            organisation ?? throw new StartupRefusal("--organisation <file> or FF_ORGANISATION is required"));
    }

    /// <summary>
    /// Runs a host (<see cref="StartAsync"/>), or, with the first argument <c>reconcile</c>, rebuilds the run index once and
    /// exits (<see cref="RunIndex"/>). A refusal to start (<see cref="StartupRefusal"/>) is written to standard error as its
    /// message alone, and the host exits 2 (LOG 494).
    /// </summary>
    public static async Task<int> RunAsync(string[] args, IEnumerable<ProviderFactory> factories, bool orchestration, bool agent, bool apiHost,
        TextWriter? error = null)
    {
        try
        {
            var (installation, organisation) = Files(args);
            var configuration = FeatureFlowConfiguration.Load(installation, organisation);
            return args.FirstOrDefault() == "reconcile"
                ? await ReconcileAsync(configuration, factories, Console.Out)
                : await StartAsync(configuration, factories, orchestration, agent, apiHost, error ?? Console.Error);
        }
        catch (StartupRefusal refusal)
        {
            await (error ?? Console.Error).WriteLineAsync(refusal.Message);
            return 2;
        }
    }

    /// <summary>
    /// Runs a host until SIGTERM or Ctrl+C, then stops its workers and endpoints and exits 0. Without its own handler a
    /// host with a web endpoint never exited on SIGTERM: ASP.NET's handler took the signal and stopped only the endpoint.
    /// When a worker fails, the host writes why to standard error, stops the rest and exits 1, so the platform restarts it.
    /// </summary>
    static async Task<int> StartAsync(FeatureFlowConfiguration configuration, IEnumerable<ProviderFactory> factories, bool orchestration, bool agent, bool apiHost,
        TextWriter error)
    {
        using var cancel = new CancellationTokenSource();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            cancel.Cancel();
        }

        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        var url = Environment.GetEnvironmentVariable("FF_API_LISTEN") ?? "http://127.0.0.1:8480";
        await using (var host = await FeatureFlowHost.StartAsync(configuration, factories, orchestration, agent, apiHost ? url : null))
        {
            if (host.ApiAddress is { } address)
                Console.WriteLine($"API listening on {address}");
            if (host.AgentEndpointAddress is { } endpoint)
                Console.WriteLine($"Agent endpoint listening on {endpoint}");
            Console.WriteLine("Started");
            if (await host.WaitAsync(cancel.Token) is { } failure)
            {
                await error.WriteLineAsync($"a Temporal worker failed, so this host is stopping: {failure}");
                return 1;
            }
        }

        Console.WriteLine("Stopped");
        return 0;
    }

    /// <summary>The <c>reconcile</c> command: the installation's record store and Temporal, one pass, a line saying what it did.</summary>
    public static async Task<int> ReconcileAsync(FeatureFlowConfiguration configuration, IEnumerable<ProviderFactory> factories, TextWriter output)
    {
        var providers = ProviderComposer.Compose(configuration.Installation, factories);
        var records = providers.Required<IRecordStoreProvider>("record_store");
        (await records.CheckAsync(CancellationToken.None)).Unwrap();
        var client = await TemporalConnection.ConnectAsync(configuration.Installation, providers);
        var result = await RunIndex.ReconcileAsync(client, configuration.Installation.TaskQueue, records, CancellationToken.None);
        await output.WriteLineAsync($"reconcile: {result.Runs} runs in Temporal on {configuration.Installation.TaskQueue}, {result.Rebuilt.Count} records rebuilt");
        foreach (var run in result.Rebuilt)
            await output.WriteLineAsync($"  {run.RunId} {run.Status}");
        return 0;
    }
}
