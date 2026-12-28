using System.Text;
using System.Text.Json;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using FeatureFlow.Providers.Testing;
using Temporalio.Testing;

namespace FeatureFlow.Engine.Tests;

/// <summary>
/// Check 21 (docs/09 section 2): a provider is asked for as the step uses it. An agent step's runtime is the instance its
/// role maps to (<c>role_mapping</c>), as the agent worker picks it, not the type's default; a dry run's is its
/// <c>dry_run</c> instance. Run start (<see cref="RunActivities.PrepareAsync"/>) on std's <c>ticket_delivery</c>, with one
/// agent-runtime instance configured, <c>present</c>; <c>absent</c> names none.
/// </summary>
public sealed class RoleInstanceTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-role-instance-" + Guid.NewGuid().ToString("N"));

    public RoleInstanceTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    /// <summary>Run start with <paramref name="defaultRuntime"/> as the installation's runtime and the given role mapping and dry-run runtime.</summary>
    async Task<List<string>> Check21Async(string defaultRuntime, IReadOnlyDictionary<string, string> roleMapping, string? dryRunRuntime = null,
        Func<string, string>? editManifest = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var artifacts = new FileSystemArtifactStore(Path.Combine(folder, Guid.NewGuid().ToString("N")));
        var std = Library.Library.Open(Path.Combine(Repository.Root, "library", "std"), new DiagnosticBag())!;
        var files = std.Files.All.ToDictionary(kv => kv.Key, kv => kv.Key == "library.yaml" && editManifest is not null ? editManifest(kv.Value) : kv.Value);
        var library = Library.Library.FromFiles(new LibraryFiles(files), new DiagnosticBag())!;
        foreach (var (_, text) in library.Files.All)
            (await artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)).Unwrap();
        var lockText = JsonSerializer.Serialize(new LibraryLock([LibraryLock.Pin(library)]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var lockRef = (await artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(lockText)), ct)).Unwrap().Id;

        string[] others = ["vcs", "code_host", "ci", "sandbox", "tracker", "validator", "record_store"];
        var instances = others.ToDictionary(t => t, t => (IReadOnlyDictionary<string, IProvider>)new Dictionary<string, IProvider> { ["one"] = new DescribedOnlyProvider(t) });
        instances["artifact_store"] = new Dictionary<string, IProvider> { ["one"] = artifacts };
        instances["agent_runtime"] = new Dictionary<string, IProvider> { ["present"] = new DescribedOnlyProvider("agent_runtime") };
        var defaults = instances.Keys.ToDictionary(k => k, k => k == "agent_runtime" ? defaultRuntime : "one");
        var dryRun = dryRunRuntime is not null;
        var dryRunInstances = dryRun ? instances.Keys.ToDictionary(k => k, k => k == "agent_runtime" ? dryRunRuntime! : "one") : new Dictionary<string, string>();
        var providers = new ProviderSet(instances, defaults, dryRunInstances);

        var installation = new InstallationConfig("localhost:7233", "default", "q", 5120, new Dictionary<string, ProviderTypeConfig>(),
            new ApiAuthConfig("local_token", null, "tester", []), 3, 10, "installation.yaml");
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "organisation.yaml")
        {
            RoleMapping = roleMapping.ToDictionary(kv => kv.Key, kv => new AgentRoleMapping(kv.Value, null)),
        };
        var activities = new RunActivities(new EngineServices(providers, installation, organisation), null);
        var start = new RunStart("run-1", "std:templates/ticket_delivery", ["acme/api"], new Dictionary<string, string> { ["ticket_id"] = "\"T-1\"" },
            lockRef, dryRun, "tester");
        var prepared = await new ActivityEnvironment().RunAsync(() => activities.PrepareAsync(start));
        return prepared.Errors.Where(e => e.Contains("check 21", StringComparison.Ordinal)).ToList();
    }

    static readonly Dictionary<string, string> None = [];

    [Fact]
    public async Task A_step_whose_role_maps_to_an_instance_not_configured_is_refused_at_run_start()
    {
        // Control: with no mapping every step uses the default instance, which is configured.
        Assert.Empty(await Check21Async("present", None));

        var refused = Assert.Single(await Check21Async("present", new Dictionary<string, string> { ["implementer"] = "absent" }));

        Assert.Contains("agent_runtime instance 'absent' (role_mapping.implementer) is not configured; needed by step implement", refused, StringComparison.Ordinal);
    }

    /// <summary>A role with no entry of its own runs on <c>role_mapping.default</c>'s instance, and the refusal names that entry (review R1-5).</summary>
    [Fact]
    public async Task A_refusal_names_the_default_entry_for_a_role_that_falls_to_it()
    {
        var refused = await Check21Async("present", new Dictionary<string, string> { ["default"] = "absent", ["implementer"] = "present" });

        var message = Assert.Single(refused);
        Assert.Contains("agent_runtime instance 'absent' (role_mapping.default)", message, StringComparison.Ordinal);
        Assert.Single(message.Split("role_mapping.").Skip(1));
    }

    [Fact]
    public async Task A_step_whose_role_maps_to_a_configured_instance_starts_although_there_is_no_default()
    {
        // Control: there is no default instance, so every agent step is refused on it.
        Assert.Contains(await Check21Async("absent", None), e => e.Contains("no agent_runtime provider is configured", StringComparison.Ordinal));

        Assert.Empty(await Check21Async("absent", new Dictionary<string, string> { ["default"] = "present" }));
    }

    [Fact]
    public async Task A_dry_run_asks_its_dry_run_instance_whatever_the_role_mapping()
    {
        Assert.Empty(await Check21Async("present", new Dictionary<string, string> { ["default"] = "absent" }, dryRunRuntime: "present"));

        var refused = await Check21Async("present", new Dictionary<string, string> { ["default"] = "present" }, dryRunRuntime: "absent");
        Assert.Contains(refused, e => e.Contains("no agent_runtime provider is configured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_library_requiring_a_provider_that_is_not_configured_is_refused_at_run_start_naming_it()
    {
        var refused = Assert.Single(await Check21Async("present", None,
            editManifest: text => text.Replace("capabilities: [code_host]", "capabilities: [code_host, notifications]", StringComparison.Ordinal)));

        Assert.Contains("no notifications provider is configured; needed by library std (requires.capabilities)", refused, StringComparison.Ordinal);
    }
}
