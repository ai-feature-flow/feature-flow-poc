using System.Reflection;
using FeatureFlow.Engine.Agent;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using FeatureFlow.Providers.Testing;
using Temporalio.Activities;
using Temporalio.Exceptions;
using Temporalio.Testing;

namespace FeatureFlow.Engine.Agent.Tests;

/// <summary>
/// The parts of an agent step, each used without the others: the workspace, the session, the collection and the
/// publishing. No agent runtime is configured: only the session is given one.
/// </summary>
public sealed class StepPartTests : IAsyncDisposable
{
    const string Branch = "ff/ticket/t1";
    const string Key = "run-1/implement/1";
    static readonly string Hidden = WorkRefs.Hidden("run-1", "implement");
    static readonly AgentWorkerOptions Options = new([], "", TimeSpan.FromSeconds(30), null, TimeSpan.FromMilliseconds(5));

    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-step-part-" + Guid.NewGuid().ToString("N"));
    readonly InMemoryForge forge = new();
    readonly RepoRef repo;
    readonly FileSystemArtifactStore store;
    readonly MemorySandbox sandboxes;
    readonly IVcsProvider vcs;
    readonly SqliteRecordStore records;
    readonly ActivityEnvironment environment = new();

    public StepPartTests()
    {
        Directory.CreateDirectory(folder);
        repo = forge.CreateRepository("acme/api", new Dictionary<string, string> { ["README.md"] = "api" });
        store = new FileSystemArtifactStore(Path.Combine(folder, "artifacts"));
        sandboxes = new MemorySandbox(() => store, forge);
        vcs = StrictAboutCancellation<IVcsProvider>.Over(new InMemoryVcs(forge));
        records = new SqliteRecordStore(Path.Combine(folder, "records.db"));
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(folder, recursive: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>A provider that refuses a cancelled token, as a real one does; the in-memory ones do not look at it.</summary>
    class StrictAboutCancellation<T> : DispatchProxy where T : class
    {
        T inner = null!;

        public static T Over(T inner)
        {
            var proxy = Create<T, StrictAboutCancellation<T>>();
            ((StrictAboutCancellation<T>)(object)proxy).inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            (args?.OfType<CancellationToken>().FirstOrDefault() ?? default).ThrowIfCancellationRequested();
            return method!.Invoke(inner, args);
        }
    }

    /// <summary>A runtime whose sessions end at once as told, and which notes how each was reached.</summary>
    sealed class NotingRuntime(string end = SessionEnd.Completed) : IAgentRuntimeProvider
    {
        public List<string> Calls { get; } = [];

        public ProviderDescription Describe() => new("agent_runtime", "noting", "test");

        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => Task.FromResult(ProviderResult<Unit>.Success(default));

        public Task<ProviderResult<AgentSession>> StartAsync(SandboxHandle sandbox, AgentTask task, AgentLimits limits, CancellationToken cancellationToken) =>
            Reached($"start {task.Session}");

        public Task<ProviderResult<AgentSession>> ContinueAsync(SandboxHandle sandbox, AgentTask task, AgentLimits limits, string message, CancellationToken cancellationToken) =>
            Reached($"continue {task.Session}: {message}");

        public Task<ProviderResult<AgentSession>> AttachAsync(SandboxHandle sandbox, AgentTask task, CancellationToken cancellationToken) =>
            Reached($"attach {task.Session}");

        public Task<ProviderResult<AgentProgress>> GetProgressAsync(AgentSession session, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderResult<AgentProgress>.Success(new AgentProgress(true, 1)));

        public Task<ProviderResult<AgentResult>> GetResultAsync(AgentSession session, CancellationToken cancellationToken) =>
            Task.FromResult(ProviderResult<AgentResult>.Success(new AgentResult(null, end)));

        public Task<ProviderResult<Unit>> StopAsync(AgentSession session, CancellationToken cancellationToken)
        {
            Calls.Add("stop");
            return Task.FromResult(ProviderResult<Unit>.Success(default));
        }

        Task<ProviderResult<AgentSession>> Reached(string call)
        {
            Calls.Add(call);
            return Task.FromResult(ProviderResult<AgentSession>.Success(new AgentSession("session", "noting")));
        }
    }

    /// <summary>Runs a part in an activity, with the step it belongs to.</summary>
    Task<T> InStepAsync<T>(Func<AgentStep, Task<T>> part, string writeAccess = "write")
    {
        var instances = new Dictionary<string, IProvider> { ["artifact_store"] = store, ["record_store"] = records }
            .ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, IProvider>)new Dictionary<string, IProvider> { ["one"] = p.Value });
        var providers = new ProviderSet(instances, instances.Keys.ToDictionary(k => k, _ => "one"), new Dictionary<string, string>());
        var contract = new StepContract([new OutcomeSpec("done", "success")], new Dictionary<string, string> { ["commits"] = "number" }, [], new Dictionary<string, string>());
        var spec = new AgentStepSpec(
            new AgentStepSettings(writeAccess, ["read"], "Do it.", null, [], new AgentStepLimits(1, 0, TimeSpan.FromHours(1)), true, "ticket", new Dictionary<string, string>(), null),
            new Dictionary<string, string> { [repo.FullName] = Branch }, new Dictionary<string, string>(), "wf", "no-lock");
        var call = new StepCall(new StepIdentity("run-1", "ticket_delivery", "implement", 1, Key), "agent", "std:roles/implementer",
            new Dictionary<string, string>(), contract, false, TimeSpan.FromMinutes(5), spec);
        return environment.RunAsync(() => part(new AgentStep(call, providers, sandboxes, vcs, ActivityExecutionContext.Current)));
    }

    StepWorkspace Workspace(AgentStep step) => new(step, async ct => (await store.PutAsync(new MemoryStream("client"u8.ToArray()), ct)).Unwrap());

    /// <summary>A sandbox with the work branch checked out, made without the workspace.</summary>
    async Task<StepCheckout> CheckoutAsync(bool reattached = false)
    {
        var start = forge.Resolve(repo, "refs/heads/main")!;
        forge.SetReference(repo, "refs/heads/" + Branch, start);
        var sandbox = (await sandboxes.CreateAsync(new SandboxSpec(Key, "/home", new Dictionary<string, string>(), []), CancellationToken.None)).Unwrap();
        var copy = new WorkingCopyRef(sandbox, AgentPaths.Default.Checkout);
        (await vcs.CheckOutAsync(repo, "refs/heads/" + Branch, start, Branch, copy, CancellationToken.None)).Unwrap();
        return new StepCheckout(copy, "main", start, start, null, reattached, false);
    }

    async Task<string> CommitAsync(WorkingCopyRef copy, string file)
    {
        forge.WorkingFiles(copy)![file] = "text";
        return (await vcs.CommitAllAsync(copy, "a change", CancellationToken.None)).Unwrap()!;
    }

    static AgentTask TaskOf(AgentStep step) => new(step.Call.Step, step.Call.What, null, step.Call.Inputs, step.Call.Contract);

    async Task<IReadOnlyList<string>> EventsAsync() =>
        (await records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, new Dictionary<string, string> { ["step_key"] = Key }, CancellationToken.None)).Unwrap()
        .Select(e => $"{e.Kind}: {e.Detail}").ToList();

    async Task SessionAsync(int number, string? end = null) =>
        (await records.AppendAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(Key, "session", "", DateTimeOffset.UtcNow, new() { Session = number, End = end })]),
            CancellationToken.None)).Unwrap();

    async Task ReportAsync(int number, StepReport? accepted, params string[] errors) =>
        (await records.AppendAsync(new RecordBatch(Reports: [new ReportRecord(Key, number, accepted is not null, accepted, errors, DateTimeOffset.UtcNow)]), CancellationToken.None)).Unwrap();

    static StepReport Report(params (string Name, string Path)[] artifacts) =>
        new("done", new Dictionary<string, string>(), artifacts.ToDictionary(a => a.Name, a => a.Path), "Did it.");

    [Fact]
    public async Task The_workspace_is_attached_to_again_by_the_next_worker_with_its_commits()
    {
        var first = await InStepAsync(async step =>
        {
            var workspace = Workspace(step);
            var checkout = await workspace.PrepareAsync();
            await CommitAsync(checkout.Copy, "a.txt");
            await workspace.PushCommitsAsync();
            return checkout;
        });
        var second = await InStepAsync(step => Workspace(step).PrepareAsync());

        Assert.Equal((false, true), (first.Reattached, second.Reattached));
        Assert.Equal(first.Copy, second.Copy);
        Assert.Equal(1, sandboxes.Counts.Created);
        Assert.Equal("text", forge.ReadFile(repo, Hidden, "a.txt"));
        Assert.Equal(first.StartRevision, forge.Resolve(repo, "refs/heads/" + Branch));
    }

    [Fact]
    public async Task A_new_workspace_starts_from_the_commits_a_failed_attempt_kept()
    {
        await InStepAsync(async step =>
        {
            var workspace = Workspace(step);
            await CommitAsync((await workspace.PrepareAsync()).Copy, "a.txt");
            await workspace.KeepCommitsAndDisposeAsync();
            return true;
        });
        Assert.Equal(0, sandboxes.Counts.Live);

        var next = await InStepAsync(step => Workspace(step).PrepareAsync());

        Assert.Equal((false, true), (next.Reattached, next.Interrupted));
        Assert.Equal("text", forge.WorkingFiles(next.Copy)!["a.txt"]);
    }

    /// <summary>The step's own token is cancelled by then, so a clean-up that used it would leave the sandbox behind.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_workspace_keeps_its_commits_and_goes_even_if_the_agent_cannot_be_stopped(bool stopFails)
    {
        var cancelling = InStepAsync(async step =>
        {
            var workspace = Workspace(step);
            await CommitAsync((await workspace.PrepareAsync()).Copy, "a.txt");
            environment.Cancel(ActivityCancelReason.CancelRequested);
            Assert.True(step.Token.IsCancellationRequested);
            await workspace.CancelAsync(_ => stopFails ? throw new InvalidOperationException("no answer") : Task.CompletedTask);
            return true;
        });

        if (stopFails)
            await Assert.ThrowsAsync<InvalidOperationException>(() => cancelling);
        else
        {
            await cancelling;
            Assert.Equal("text", forge.ReadFile(repo, Hidden, "a.txt"));
        }

        Assert.Equal(0, sandboxes.Counts.Live);
        Assert.Contains("cancelled: the step was cancelled; its sandbox was removed", await EventsAsync());
    }

    async Task<IReadOnlyList<string>> SessionCallsAsync(NotingRuntime runtime, bool reattached, Func<StepSession, Task> act)
    {
        var checkout = await CheckoutAsync(reattached);
        await InStepAsync(async step =>
        {
            await act(new StepSession(step, TaskOf(step), runtime, Options, checkout, () =>
            {
                runtime.Calls.Add("push");
                return Task.CompletedTask;
            }));
            return true;
        });
        return runtime.Calls;
    }

    [Fact]
    public async Task A_session_is_started_and_continued_with_a_correction()
    {
        var calls = await SessionCallsAsync(new NotingRuntime(), reattached: false, async session =>
        {
            await session.OpenAsync();
            Assert.Equal(SessionEnd.Completed, (await session.RunAsync()).End);
            session.Continue("fix it");
            await session.RunAsync();
        });

        Assert.Equal(["start 1", "push", "continue 2: fix it", "push"], calls);
        Assert.Equal(["session: 1 started", "session: 1 ended completed", "session: 2 started", "session: 2 ended completed"],
            (await EventsAsync()).Where(e => e.StartsWith("session", StringComparison.Ordinal)));
    }

    /// <summary>In the same sandbox a running session is attached to and a lost one continued; a new sandbox holds neither.</summary>
    [Theory]
    [InlineData(true, null, "attach 1")]
    [InlineData(true, SessionEnd.Lost, "continue 2: Your previous session was interrupted. Carry on with the task from where you were.")]
    [InlineData(false, null, "start 2")]
    public async Task The_next_worker_takes_up_the_session_the_records_name(bool reattached, string? end, string first)
    {
        await SessionAsync(1);
        if (end is not null)
            await SessionAsync(1, end);

        var calls = await SessionCallsAsync(new NotingRuntime(), reattached, async session =>
        {
            await session.OpenAsync();
            await session.RunAsync();
        });

        Assert.Equal([first, "push"], calls);
    }

    [Fact]
    public async Task A_session_that_stopped_resumably_is_an_infrastructure_failure_after_its_commits_are_pushed()
    {
        var runtime = new NotingRuntime(SessionEnd.ModelUnreachable);

        var failure = await Assert.ThrowsAsync<ApplicationFailureException>(() => SessionCallsAsync(runtime, reattached: false, async session =>
        {
            await session.OpenAsync();
            await session.RunAsync();
        }));

        Assert.Equal("infrastructure", failure.ErrorType);
        Assert.Equal(["start 1", "push"], runtime.Calls);
    }

    [Fact]
    public async Task A_cancelled_steps_session_is_stopped_from_the_records()
    {
        await SessionAsync(3);
        var runtime = new NotingRuntime();

        await InStepAsync(async step =>
        {
            environment.Cancel(ActivityCancelReason.CancelRequested);
            await StepSession.StopAsync(step, TaskOf(step), runtime, SandboxHandle.None);
            return true;
        });

        Assert.Equal(["attach 3", "stop"], runtime.Calls);
    }

    [Fact]
    public async Task The_collection_takes_an_accepted_report_with_its_artifacts_stored()
    {
        var sandbox = (await CheckoutAsync()).Copy.Sandbox;
        sandboxes.WriteFile(sandbox, $"{AgentPaths.Default.Output}/notes.md", "the notes");
        await ReportAsync(1, Report(("notes", "notes.md")));

        var (collected, _) = await InStepAsync(step => new StepCollection(step, sandbox).CollectAsync(new AgentResult(null, SessionEnd.Completed)));

        Assert.Equal("notes.md", collected!.Paths["notes"]);
        await using var stored = (await store.GetAsync(new ArtifactRef(collected.Report.Artifacts["notes"]), CancellationToken.None)).Unwrap();
        Assert.Equal("the notes", await new StreamReader(stored).ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_collection_asks_for_a_correction_within_the_correction_turns_and_then_fails_the_attempt()
    {
        await ReportAsync(1, null, "outcome is missing");
        var result = new AgentResult(null, SessionEnd.Completed);

        await InStepAsync(async step =>
        {
            var collection = new StepCollection(step, SandboxHandle.None);
            var (collected, correction) = await collection.CollectAsync(result);
            Assert.Null(collected);
            Assert.Contains("- outcome is missing", correction, StringComparison.Ordinal);

            await ReportAsync(2, null, "outcome is still missing");
            var failure = await Assert.ThrowsAsync<StepWorkException>(() => collection.CollectAsync(result));
            Assert.Contains("rejected 2 times", failure.Message, StringComparison.Ordinal);
            return true;
        });
    }

    Task<StepOutcome> PublishAsync(StepCheckout checkout, CollectedReport collected, Func<Task> push, string writeAccess = "write") =>
        InStepAsync(step => new StepPublishing(step, checkout, push).PublishAsync(collected), writeAccess);

    [Fact]
    public async Task Publishing_moves_the_work_branch_once_the_commits_are_pushed()
    {
        var checkout = await CheckoutAsync();
        var head = await CommitAsync(checkout.Copy, "a.txt");

        var outcome = await PublishAsync(checkout, new CollectedReport(Report(), new Dictionary<string, string>()), async () =>
        {
            Assert.Equal(checkout.StartRevision, forge.Resolve(repo, "refs/heads/" + Branch));
            var bundle = (await vcs.FetchCommitsAsync(checkout.Copy, checkout.StartRevision, CancellationToken.None)).Unwrap();
            (await vcs.PushAsync(repo, Hidden, bundle.Head, bundle, null, CancellationToken.None)).Unwrap();
        });

        Assert.Equal("1", outcome.Report!.Outputs["commits"]);
        Assert.Equal(head, forge.Resolve(repo, "refs/heads/" + Branch));
        // The sandbox is the workspace's to remove.
        Assert.Equal(1, sandboxes.Counts.Live);
    }

    [Theory]
    [InlineData("write", "which it also reported as an artifact")]
    [InlineData("none", "a role with no write access committed")]
    public async Task Publishing_refuses_a_committed_artifact_and_a_read_only_roles_commit(string writeAccess, string reason)
    {
        var checkout = await CheckoutAsync();
        await CommitAsync(checkout.Copy, "notes.md");

        var refused = await Assert.ThrowsAsync<StepWorkException>(() => PublishAsync(checkout,
            new CollectedReport(Report(("notes", "stored")), new Dictionary<string, string> { ["notes"] = "notes.md" }), async () =>
            {
                var bundle = (await vcs.FetchCommitsAsync(checkout.Copy, checkout.StartRevision, CancellationToken.None)).Unwrap();
                (await vcs.PushAsync(repo, Hidden, bundle.Head, bundle, null, CancellationToken.None)).Unwrap();
            }, writeAccess));

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Equal(checkout.StartRevision, forge.Resolve(repo, "refs/heads/" + Branch));
    }
}
