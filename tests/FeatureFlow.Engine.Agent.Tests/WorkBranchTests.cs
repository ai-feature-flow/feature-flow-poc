using System.Reflection;
using FeatureFlow.Engine.Agent;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using FeatureFlow.Providers.Testing;
using Temporalio.Testing;

namespace FeatureFlow.Engine.Agent.Tests;

/// <summary>
/// The first step to touch a repository creates the run's work branch (docs/04 section 7). A step that finds no branch,
/// and is refused when it creates one because another step was first, uses that step's branch and goes on.
/// </summary>
public sealed class WorkBranchTests : IAsyncDisposable
{
    const string Branch = "ff/ticket/t1";

    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-work-branch-" + Guid.NewGuid().ToString("N"));
    readonly InMemoryForge forge = new();
    readonly RepoRef repo;
    readonly SqliteRecordStore records;
    readonly IVcsProvider vcs;
    readonly AgentActivities activities;

    public WorkBranchTests()
    {
        Directory.CreateDirectory(folder);
        repo = forge.CreateRepository("acme/api", new Dictionary<string, string> { ["README.md"] = "api" });
        var store = new FileSystemArtifactStore(Path.Combine(folder, "artifacts"));
        records = new SqliteRecordStore(Path.Combine(folder, "records.db"));
        vcs = DispatchProxy.Create<IVcsProvider, RacedVcs>();
        ((RacedVcs)vcs).Inner = new InMemoryVcs(forge);
        var client = Path.Combine(folder, "ff-sandbox");
        File.WriteAllText(client, "a stand-in for the sandbox client");
        var instances = new Dictionary<string, IProvider>
        {
            ["vcs"] = vcs,
            ["sandbox"] = new MemorySandbox(() => store, forge),
            ["agent_runtime"] = new ScriptedAgentRuntime(FakeScript.Empty, () => store),
            ["artifact_store"] = store,
            ["record_store"] = records,
            ["code_host"] = new InMemoryCodeHost(forge),
        }.ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, IProvider>)new Dictionary<string, IProvider> { ["one"] = p.Value });
        activities = new AgentActivities(new ProviderSet(instances, instances.Keys.ToDictionary(k => k, _ => "one"), new Dictionary<string, string>()),
            StepTokens.FromSecret("test"), new AgentWorkerOptions(["http://127.0.0.1:9"], "http://127.0.0.1:9/model", TimeSpan.FromSeconds(30), client, TimeSpan.FromMilliseconds(5)));
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(folder, recursive: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>The memory VCS, which runs <see cref="FoundMissing"/> after a step has read that the work branch does not exist and before it is told.</summary>
    class RacedVcs : DispatchProxy
    {
        public IVcsProvider Inner { get; set; } = null!;

        public Func<Task> FoundMissing { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(Inner, args);
            return method.Name == nameof(IVcsProvider.ResolveAsync) && args![1] is "refs/heads/" + Branch ? Raced((Task<ProviderResult<string?>>)result!) : result;
        }

        async Task<ProviderResult<string?>> Raced(Task<ProviderResult<string?>> read)
        {
            var result = await read;
            if (result is { Ok: true, Value: null })
                await FoundMissing();
            return result;
        }
    }

    async Task<StepOutcome> RunAsync(string step)
    {
        var contract = new StepContract([new OutcomeSpec("done", "success")], new Dictionary<string, string>(), [], new Dictionary<string, string>());
        var spec = new AgentStepSpec(
            new AgentStepSettings("none", ["read"], "Review it.", null, [], new AgentStepLimits(0, 0, TimeSpan.FromHours(1)), false, "ticket", new Dictionary<string, string>(), null),
            new Dictionary<string, string> { [repo.FullName] = Branch }, new Dictionary<string, string>(), "wf", "no-lock");
        var call = new StepCall(new StepIdentity("run-1", "ticket_delivery", step, 1, $"run-1/{step}/1"), "agent", "std:roles/reviewer",
            new Dictionary<string, string>(), contract, false, TimeSpan.FromMinutes(5), spec);
        return await new ActivityEnvironment().RunAsync(() => activities.RunAgentStepAsync(call));
    }

    async Task<string> StartedAtAsync(string step) =>
        Assert.Single((await records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, new Dictionary<string, string> { ["step_key"] = $"run-1/{step}/1" },
            TestContext.Current.CancellationToken)).Value!, e => e.Kind == "start").Detail;

    /// <summary>Both steps read that the branch does not exist before either creates it: one creates it, and both report.</summary>
    [Fact]
    public async Task Two_steps_that_create_the_work_branch_at_once_both_go_on()
    {
        var missing = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((RacedVcs)vcs).FoundMissing = () =>
        {
            if (Interlocked.Increment(ref missing) == 2)
                both.SetResult();
            return both.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };

        var outcomes = await Task.WhenAll(RunAsync("review_a"), RunAsync("review_b"));

        Assert.All(outcomes, o => Assert.True(o.Kind == StepOutcome.Reported, o.Reason));
        Assert.Equal(2, missing);
        Assert.Single(outcomes, o => o.Events!.Any(e => e.StartsWith("created branch", StringComparison.Ordinal)));
    }

    /// <summary>The other step has already committed to the branch it created: this step starts from that commit, not from the parent's head.</summary>
    [Fact]
    public async Task A_step_that_loses_the_race_starts_from_the_branch_as_it_is()
    {
        var head = "";
        ((RacedVcs)vcs).FoundMissing = () =>
        {
            head = forge.Commit(repo, Branch, new Dictionary<string, string?> { ["a.txt"] = "a" }, from: "main");
            return Task.CompletedTask;
        };

        var outcome = await RunAsync("review");

        Assert.True(outcome.Kind == StepOutcome.Reported, outcome.Reason);
        Assert.Equal($"{repo.FullName} {head}", await StartedAtAsync("review"));
    }
}
