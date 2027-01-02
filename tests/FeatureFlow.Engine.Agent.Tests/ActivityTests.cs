using System.Text.Json.Nodes;
using FeatureFlow.Engine.Agent;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.ClaudeCode;
using FeatureFlow.Providers.CopilotCli;
using FeatureFlow.Providers.Local;
using FeatureFlow.Providers.Testing;
using Temporalio.Activities;
using Temporalio.Testing;

namespace FeatureFlow.Engine.Agent.Tests;

/// <summary>
/// An agent step records its session's activity while the session runs (live activity): the real runtime reads the CLI's
/// output from a memory sandbox as it grows, and the agent activity appends the entries at most every flush and when the
/// session ends, at most <see cref="StepSession.ActivityCap"/> of them, then one <c>truncated</c> entry. Both runtimes.
/// </summary>
public sealed class ActivityTests : IAsyncDisposable
{
    const string Key = "run-1/implement/1";

    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-activity-" + Guid.NewGuid().ToString("N"));
    readonly InMemoryForge forge = new();
    readonly RepoRef repo;
    readonly FileSystemArtifactStore store;
    readonly MemorySandbox sandbox;
    readonly Watched records;

    public ActivityTests()
    {
        Directory.CreateDirectory(folder);
        repo = forge.CreateRepository("acme/api", new Dictionary<string, string> { ["README.md"] = "api" });
        store = new FileSystemArtifactStore(Path.Combine(folder, "artifacts"));
        sandbox = new MemorySandbox(() => store, forge) { NetworkAccess = NetworkAccessModes.Allowlist };
        records = new Watched(new SqliteRecordStore(Path.Combine(folder, "records.db")));
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(folder, recursive: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>A record store that keeps every batch appended, in order, and refuses the first <see cref="RefuseActivity"/> batches of activity.</summary>
    sealed class Watched(SqliteRecordStore inner) : IRecordStoreProvider
    {
        readonly List<RecordBatch> batches = [];

        public int RefuseActivity { get; set; }

        /// <summary>Called when a batch records that a session started.</summary>
        public Action? SessionStarted { get; set; }

        /// <summary>Called with the kind of each event recorded.</summary>
        public Action<string>? EventRecorded { get; set; }

        public bool RefuseQueries { get; set; }

        public IReadOnlyList<RecordBatch> Batches
        {
            get
            {
                lock (batches)
                    return batches.ToList();
            }
        }

        public ProviderDescription Describe() => inner.Describe();

        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => inner.CheckAsync(cancellationToken);

        public Task<ProviderResult<Unit>> AppendAsync(RecordBatch batch, CancellationToken cancellationToken)
        {
            lock (batches)
            {
                batches.Add(batch);
                if (batch.Activity is { Count: > 0 } && RefuseActivity > 0)
                {
                    RefuseActivity--;
                    return Task.FromResult(ProviderResult<Unit>.Failure("unreachable", "the record store is down"));
                }
            }

            if (batch.AgentEvents?.Any(e => e is { Kind: "session", Detail: "1 started" }) == true)
                SessionStarted?.Invoke();
            foreach (var e in batch.AgentEvents ?? [])
                EventRecorded?.Invoke(e.Kind);
            return inner.AppendAsync(batch, cancellationToken);
        }

        public Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
            RefuseQueries
                ? Task.FromResult(ProviderResult<IReadOnlyList<T>>.Failure("unreachable", "the record store is down"))
                : inner.QueryAsync<T>(queryName, parameters, cancellationToken);
    }

    public static TheoryData<string> Runtimes => ["claude_code", "copilot_cli"];

    /// <summary>The CLI's output lines for a message, the shell calls <c>echo one</c> and <c>sleep 8</c>, and <paramref name="messages"/> more.</summary>
    static IReadOnlyList<string> Output(string runtime, int messages = 0)
    {
        JsonObject Message(string text) => runtime == "claude_code"
            ? new JsonObject { ["type"] = "assistant", ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) } }
            : new JsonObject { ["type"] = "assistant.message", ["data"] = new JsonObject { ["content"] = text } };
        IEnumerable<JsonObject> Shell(string id, string command, string output) => runtime == "claude_code"
            ?
            [
                new JsonObject
                {
                    ["type"] = "assistant",
                    ["message"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = command } }),
                    },
                },
                new JsonObject
                {
                    ["type"] = "user",
                    ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = output }) },
                },
            ]
            :
            [
                new JsonObject { ["type"] = "tool.execution_start", ["data"] = new JsonObject { ["toolCallId"] = id, ["toolName"] = "bash", ["arguments"] = new JsonObject { ["command"] = command } } },
                new JsonObject { ["type"] = "tool.execution_complete", ["data"] = new JsonObject { ["toolCallId"] = id, ["success"] = true, ["result"] = new JsonObject { ["content"] = output } } },
            ];
        JsonObject[] events =
        [
            Message("Looking"),
            .. Shell("c1", "echo one", "one\n"),
            .. Shell("c2", "sleep 8", ""),
            .. Enumerable.Range(1, messages).Select(i => Message($"Message {i}")),
        ];
        return events.Select(e => e.ToJsonString() + "\n").ToList();
    }

    static IReadOnlyDictionary<string, IProvider> One(IProvider provider) => new Dictionary<string, IProvider> { ["one"] = provider };

    async Task<StepOutcome> RunAsync(string runtime, IReadOnlyList<string> chunks, TimeSpan flush, ActivityEnvironment? environment = null, string? setup = null)
    {
        if (setup is not null)
            forge.Commit(repo, "refs/heads/main", new Dictionary<string, string?>
            {
                ["feature-flow.yaml"] = $"api_version: feature-flow/v1\nkind: repository\nsetup: {{ commands: [\"{setup}\"] }}\n",
            }, "manifest");
        sandbox.On(new SandboxRule(runtime == "claude_code" ? "--output-format.? .?stream-json" : "--output-format.? .?json", Chunks: chunks));
        var client = Path.Combine(folder, "ff-sandbox");
        await File.WriteAllTextAsync(client, "a stand-in for the sandbox client", TestContext.Current.CancellationToken);
        IProvider agent = runtime == "claude_code"
            ? new ClaudeCodeRuntime(new ClaudeCodeOptions("claude-haiku-4-5"), () => sandbox, () => store)
            : new CopilotCliRuntime(new CopilotCliOptions("claude-haiku-4.5"), () => sandbox, () => store);
        var instances = new Dictionary<string, IReadOnlyDictionary<string, IProvider>>
        {
            ["vcs"] = One(new InMemoryVcs(forge)),
            ["sandbox"] = One(sandbox),
            ["agent_runtime"] = One(agent),
            ["artifact_store"] = One(store),
            ["record_store"] = One(records),
            ["code_host"] = One(new InMemoryCodeHost(forge)),
        };
        var providers = new ProviderSet(instances, instances.Keys.ToDictionary(k => k, _ => "one"), new Dictionary<string, string>());
        var activities = new AgentActivities(providers, StepTokens.FromSecret("test"),
            new AgentWorkerOptions(["http://127.0.0.1:9"], "http://127.0.0.1:9/model", TimeSpan.FromSeconds(30), client, TimeSpan.FromMilliseconds(5), flush));
        var contract = new StepContract([new OutcomeSpec("done", "success")], new Dictionary<string, string>(), [], new Dictionary<string, string>());
        var spec = new AgentStepSpec(
            new AgentStepSettings("none", ["read", "shell"], "Implement it.", null, [], new AgentStepLimits(0, 0, TimeSpan.FromHours(1)), false, "ticket", new Dictionary<string, string>(), null),
            new Dictionary<string, string> { [repo.FullName] = "ff/ticket/t1" }, new Dictionary<string, string>(), "wf", "no-lock");
        var call = new StepCall(new StepIdentity("run-1", "ticket_delivery", "implement", 1, Key), "agent", "std:roles/implementer",
            new Dictionary<string, string>(), contract, false, TimeSpan.FromMinutes(5), spec);
        return await (environment ?? new ActivityEnvironment()).RunAsync(() => activities.RunAgentStepAsync(call));
    }

    async Task<IReadOnlyList<ActivityRecord>> ActivityAsync() =>
        (await records.QueryAsync<ActivityRecord>(Queries.Activity, new Dictionary<string, string> { ["run_id"] = "run-1", ["step_id"] = "implement" },
            TestContext.Current.CancellationToken)).Value!;

    /// <summary>The index of the batch that recorded the session's end.</summary>
    int Ended() => records.Batches.ToList().FindIndex(b => b.AgentEvents?.Any(e => e is { Kind: "session", Detail: "1 ended completed" }) == true);

    /// <summary>
    /// The output arrives a half line at a time while the CLI runs: each message and tool call is recorded once, in order,
    /// tagged with the run, step, execution and session, and recorded before the session ends, in more than one batch.
    /// </summary>
    [Theory]
    [MemberData(nameof(Runtimes))]
    public async Task Activity_is_recorded_while_the_session_runs(string runtime)
    {
        var chunks = Output(runtime).SelectMany(l => new[] { l[..(l.Length / 2)], l[(l.Length / 2)..] }).ToList();

        await RunAsync(runtime, chunks, TimeSpan.Zero);

        var activity = await ActivityAsync();
        Assert.Equal([
            (1, ActivityKinds.Message, null, "Looking", null),
            (2, ActivityKinds.ToolStarted, "c1", null, "{\n  \"command\": \"echo one\"\n}"),
            (3, ActivityKinds.ToolFinished, "c1", null, "one\n"),
            (4, ActivityKinds.ToolStarted, "c2", null, "{\n  \"command\": \"sleep 8\"\n}"),
            (5, ActivityKinds.ToolFinished, "c2", null, ""),
        ], activity.Select(a => (a.Sequence, a.Kind, a.CallId, a.Text, a.Detail)));
        Assert.All(activity, a => Assert.Equal(("run-1", "implement", 1, 1), (a.RunId, a.StepId, a.Execution, a.Session)));
        var batches = records.Batches.Select((b, i) => (b, i)).Where(x => x.b.Activity is { Count: > 0 }).Select(x => x.i).ToList();
        Assert.True(batches.Count > 1, $"the activity was recorded in {batches.Count} batch");
        Assert.True(batches[^1] < Ended(), "the activity was recorded after the session ended");
    }

    /// <summary>
    /// A cancelled step (an abort) stops its agent and removes its sandbox, though its own token is cancelled by then and
    /// even when the record store does not answer.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_steps_sandbox_is_removed(bool storeDown)
    {
        var environment = new ActivityEnvironment();
        records.SessionStarted = () =>
        {
            records.RefuseQueries = storeDown;
            environment.Cancel(ActivityCancelReason.CancelRequested);
        };

        var ended = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync("claude_code", Output("claude_code", messages: 1000), TimeSpan.Zero, environment));

        Assert.Equal(!storeDown, ended is OperationCanceledException);
        Assert.Equal("not_found", (await sandbox.AttachAsync(Key, TestContext.Current.CancellationToken)).Error?.Reason);
        Assert.Contains(records.Batches.SelectMany(b => b.AgentEvents ?? []), e => e is { Kind: "cancelled", Detail: "the step was cancelled; its sandbox was removed" });
    }

    /// <summary>Temporal starts a step again when its worker is silent, so a long preparation is not silent.</summary>
    [Fact]
    public async Task A_step_heartbeats_while_its_sandbox_is_prepared()
    {
        var (beats, whilePreparing) = (0, 0);
        var environment = new ActivityEnvironment { Heartbeater = _ => Interlocked.Increment(ref beats) };
        records.SessionStarted = () => whilePreparing = Volatile.Read(ref beats);
        // The setup command runs for about three seconds: one chunk is shown every 100 ms.
        sandbox.On(new SandboxRule("slow-setup", Chunks: Enumerable.Repeat("", 30).ToList()));

        await RunAsync("claude_code", Output("claude_code"), TimeSpan.Zero, environment, setup: "slow-setup");

        Assert.True(whilePreparing >= 2, $"{whilePreparing} heartbeats before the session started");
    }

    /// <summary>
    /// An attempt Temporal gave up on, though its worker lives, shares its sandbox and token with the attempt that took
    /// over: however it ends, it leaves both alone. With no newer attempt, its run has gone, and both go.
    /// </summary>
    [Theory]
    [InlineData("gone", true)]
    [InlineData("gone", false)]
    [InlineData("failed", true)]
    [InlineData("failed", false)]
    [InlineData("completed", true)]
    [InlineData("completed", false)]
    public async Task Only_the_latest_attempt_removes_the_steps_sandbox_and_revokes_its_token(string end, bool superseded)
    {
        var environment = new ActivityEnvironment();
        records.SessionStarted = () =>
        {
            if (superseded)
                Append(new RecordBatch(AgentSteps: [StepRecord() with { Attempt = "newer" }]));
            if (end == "completed")
                Append(new RecordBatch(Reports: [new ReportRecord(Key, 1, true,
                    new StepReport("done", new Dictionary<string, string>(), new Dictionary<string, string>(), "Did it."), [], DateTimeOffset.UtcNow)]));
            if (end == "gone")
                environment.Cancel(ActivityCancelReason.GoneFromServer);
        };

        var run = RunAsync("claude_code", Output("claude_code", messages: end == "gone" ? 1000 : 0), TimeSpan.Zero, environment);
        if (end == "gone")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else
            Assert.Equal(end == "failed" ? StepOutcome.WorkFailed : StepOutcome.Reported, (await run).Kind);

        Assert.Equal(superseded, (await sandbox.AttachAsync(Key, TestContext.Current.CancellationToken)).Ok);
        Assert.Equal(!superseded, StepRecord().Revoked);

        void Append(RecordBatch batch) => records.AppendAsync(batch, CancellationToken.None).GetAwaiter().GetResult().Unwrap();

        AgentStepRecord StepRecord() => records.QueryAsync<AgentStepRecord>(Queries.AgentStep, new Dictionary<string, string> { ["step_key"] = Key },
            CancellationToken.None).GetAwaiter().GetResult().Unwrap().Single();
    }

    /// <summary>A step cancelled while it prepares leaves no sandbox, its own or an earlier attempt's.</summary>
    [Theory]
    [InlineData("start")]
    [InlineData("manifest")]
    [InlineData("sandbox")]
    public async Task A_step_cancelled_while_it_prepares_leaves_no_sandbox(string at)
    {
        (await sandbox.CreateAsync(new SandboxSpec(Key, "/home", new Dictionary<string, string>(), []), TestContext.Current.CancellationToken)).Unwrap();
        var environment = new ActivityEnvironment();
        records.EventRecorded = kind =>
        {
            if (kind == at)
                environment.Cancel(ActivityCancelReason.CancelRequested);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync("claude_code", Output("claude_code", messages: 1000), TimeSpan.Zero, environment, "setup"));

        Assert.Equal(0, sandbox.Counts.Live);
    }

    /// <summary>The step's events, which its page shows, say what its sandbox could reach.</summary>
    [Fact]
    public async Task The_sandbox_event_records_its_network_access()
    {
        await RunAsync("claude_code", Output("claude_code"), TimeSpan.Zero);

        var created = Assert.Single(records.Batches.SelectMany(b => b.AgentEvents ?? []), e => e.Kind == "sandbox");
        Assert.Matches(@"^created \S+ \(network access: allowlist\)$", created.Detail);
    }

    /// <summary>With a long flush, the session's activity is recorded once, when it ends.</summary>
    [Theory]
    [MemberData(nameof(Runtimes))]
    public async Task Activity_is_recorded_at_most_every_flush_and_when_the_session_ends(string runtime)
    {
        await RunAsync(runtime, Output(runtime), TimeSpan.FromHours(1));

        var batches = records.Batches.Where(b => b.Activity is { Count: > 0 }).ToList();
        Assert.Equal(5, Assert.Single(batches).Activity!.Count);
    }

    /// <summary>
    /// Activity is best effort: a refused write neither fails the attempt nor loses its entries, which the next flush
    /// records. The session still ends and is collected.
    /// </summary>
    [Theory]
    [MemberData(nameof(Runtimes))]
    public async Task A_refused_activity_write_is_retried_at_the_next_flush_and_the_step_goes_on(string runtime)
    {
        records.RefuseActivity = 1;

        await RunAsync(runtime, Output(runtime).SelectMany(l => new[] { l[..(l.Length / 2)], l[(l.Length / 2)..] }).ToList(), TimeSpan.Zero);

        Assert.Equal(0, records.RefuseActivity);
        Assert.True(Ended() >= 0, "the session's end was not recorded");
        Assert.Equal(Enumerable.Range(1, 5), (await ActivityAsync()).Select(a => a.Sequence));
    }

    /// <summary>Past the cap, one <c>truncated</c> entry at the last sequence, and nothing more; the transcript holds the rest.</summary>
    [Theory]
    [MemberData(nameof(Runtimes))]
    public async Task A_sessions_activity_is_capped_then_marked_truncated(string runtime)
    {
        var output = Output(runtime, messages: StepSession.ActivityCap + 100);

        await RunAsync(runtime, [string.Concat(output.Take(300)), string.Concat(output.Skip(300))], TimeSpan.Zero);

        var activity = await ActivityAsync();
        Assert.Equal(StepSession.ActivityCap + 1, activity.Count);
        Assert.Equal(Enumerable.Range(1, StepSession.ActivityCap), activity.Take(StepSession.ActivityCap).Select(a => a.Sequence));
        Assert.Equal((int.MaxValue, ActivityKinds.Truncated), (activity[^1].Sequence, activity[^1].Kind));
    }
}
