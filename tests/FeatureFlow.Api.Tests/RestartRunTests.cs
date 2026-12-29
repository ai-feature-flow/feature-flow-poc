using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Api.Tests;

/// <summary><c>POST /runs/{id}/restart</c> (docs/05 section 5): a new run that goes on from an ended one, and what is refused.</summary>
public sealed class RestartRunTests : IAsyncDisposable
{
    const string Repo = "acme/api";
    readonly string root = Path.Combine(Path.GetTempPath(), "ff-restart-" + Guid.NewGuid().ToString("N"));
    readonly InMemoryForge forge = new();
    readonly PausingCodeHost codeHost;
    readonly ApiWorld world;

    public RestartRunTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "templates"));
        File.WriteAllText(Path.Combine(root, "library.yaml"), "name: probe\nversion: 0.1.0\nentrypoints:\n  - { template: two }\n");
        File.WriteAllText(Path.Combine(root, "templates", "two.yaml"), """
            api_version: feature-flow/v1
            kind: template
            metadata: { name: two, level: ticket }
            defaults:
              routes:
                by_class: { failure: { end: failed }, blocked: { end: failed } }
            steps:
              - id: look
                action: repo.inspect
              - id: check
                protected: true
                action: repo.inspect
              - id: ship
                action: repo.inspect
                routes: { inspected: { end: completed } }
            """);
        forge.Protect(forge.CreateRepository(Repo, null), new BranchProtection("main", true, true, 1, []));
        codeHost = (PausingCodeHost)(object)DispatchProxy.Create<ICodeHostProvider, PausingCodeHost>();
        codeHost.Inner = new InMemoryCodeHost(forge);
        world = new ApiWorld(new OrganisationConfig("t", [new LibrarySourceConfig("probe", "directory", root)], new PolicyConfig([], null, null, null, null), ""),
            codeHost: (ICodeHostProvider)(object)codeHost);
    }

    public async ValueTask DisposeAsync()
    {
        await world.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    /// <summary>A code host that runs <see cref="Reading"/> before it answers a call, so a test can act while the API waits.</summary>
    public class PausingCodeHost : DispatchProxy
    {
        public ICodeHostProvider Inner { get; set; } = null!;
        public Func<Task>? Reading { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            // The API's request is not on a thread the inner request needs.
            if (Reading is { } reading)
                Task.Run(reading).GetAwaiter().GetResult();
            return method!.Invoke(Inner, args);
        }
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    async Task<string> StartAsync(string more = "")
    {
        var (status, body) = await ApiWorld.PostAsync(world.As("eve", "steerer"), "runs", $$"""{ "template": "probe:templates/two", "repositories": ["{{Repo}}"]{{more}} }""");
        Assert.True(status == HttpStatusCode.Created, body);
        return JsonSerializer.Deserialize<StartRunResponse>(body, ApiJson.Options)!.RunId;
    }

    /// <summary>The run aborted while its first step ran, with its state stored as the engine stores it.</summary>
    async Task EndAsync(string runId)
    {
        var run = (await world.Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = runId }, Ct)).Unwrap().Single();
        var libraries = new LibrarySet(Library.Library.Open(root, new DiagnosticBag())!);
        var (core, diagnostics) = RunCore.Start(libraries, LibraryReference.TryParse(run.Template)!, new RunInfo(runId, run.Repositories, new Dictionary<string, YNode>()));
        Assert.True(core is not null, string.Join("; ", diagnostics));
        core.Advance();
        core.Apply(new RunAborted("wrong"));
        var state = await world.StoreAsync(RunCore.WriteState(core.Snapshot()));
        var now = DateTimeOffset.UtcNow;
        (await world.Records.AppendAsync(new RecordBatch([run with { Status = "aborted", UpdatedAt = now }],
            Artifacts: [new ArtifactRecord(runId, "", 0, ArtifactNames.RunState, ArtifactNames.RunState, state, null, false, now)]), Ct)).Unwrap();
    }

    async Task<(HttpStatusCode Status, string Text)> RestartAsync(string runId, string body = "{}", string roles = "steerer")
    {
        var (status, text) = await ApiWorld.PostAsync(world.As("ann", roles), $"runs/{runId}/restart", body);
        return (status, status == HttpStatusCode.Created ? JsonSerializer.Deserialize<StartRunResponse>(text, ApiJson.Options)!.RunId
            : JsonSerializer.Deserialize<ErrorResponse>(text, ApiJson.Options)!.Error);
    }

    async Task<RunDetail> ShowAsync(string runId) =>
        JsonSerializer.Deserialize<RunDetail>(await world.As("ann", "steerer").GetStringAsync("runs/" + runId, Ct), ApiJson.Options)!;

    [Fact]
    public async Task An_aborted_run_is_restarted_from_a_step_as_a_new_run_and_each_links_to_the_other()
    {
        var old = await StartAsync();
        await EndAsync(old);

        var (status, started) = await RestartAsync(old, """{ "step_id": "look", "reason": "the ticket is right now" }""");

        Assert.True(status == HttpStatusCode.Created, started);
        var (first, second) = (world.Temporal.Starts[0], world.Temporal.Starts[1]);
        Assert.Equal((started, old, old), (second.RunId, second.RestartedFrom, second.WorkRunId));
        Assert.Equal((old, "look", "ann", "the ticket is right now"), (second.Restart!.RunId, second.Restart.StepId, second.Restart.Actor, second.Restart.Reason));
        Assert.Equal((first.Template, first.LockRef, "ann"), (second.Template, second.LockRef, second.Requester));
        Assert.Equal(old, (await ShowAsync(started)).Run.RestartedFrom);
        var shown = await ShowAsync(old);
        Assert.Equal(started, shown.Run.RestartedAs);
        Assert.Equal(("restart", "ann", "look"), (shown.Overrides.Single().Key, shown.Overrides.Single().Actor, shown.Overrides.Single().StepId));

        // The line goes on from its last run only.
        var (again, refusal) = await RestartAsync(old);
        Assert.Equal((HttpStatusCode.BadRequest, $"run {old} was already restarted, as {started}: restart that run"), (again, refusal));
        // Neither what it was started with nor its state is listed among its artifacts.
        Assert.Empty(JsonSerializer.Deserialize<ArtifactList>(await world.As("ann", "steerer").GetStringAsync($"runs/{old}/artifacts", Ct), ApiJson.Options)!.Artifacts);
    }

    /// <summary>What the first requester asked holds for the line of runs: a restart does not loosen it (docs/05 section 6.1).</summary>
    [Fact]
    public async Task A_restart_keeps_that_a_person_approves_every_plan()
    {
        var old = await StartAsync(", \"approve_plans\": true");
        await EndAsync(old);

        var (status, text) = await RestartAsync(old);

        Assert.True(status == HttpStatusCode.Created, text);
        Assert.Equal([true, true], world.Temporal.Starts.Select(s => s.ApprovePlans));
    }

    [Fact]
    public async Task A_restart_whose_start_fails_is_a_failed_run_that_can_be_restarted_itself()
    {
        var old = await StartAsync();
        await EndAsync(old);
        world.Temporal.Down = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await RestartAsync(old, """{ "step_id": "look" }""")).Status);
        var failed = (await ShowAsync(old)).Run.RestartedAs!;
        Assert.Equal(("failed", old), ((await ShowAsync(failed)).Run.Status, (await ShowAsync(failed)).Run.RestartedFrom));

        world.Temporal.Down = false;
        var (status, started) = await RestartAsync(failed);
        Assert.True(status == HttpStatusCode.Created, started);
        // It goes on from the state of the run that had one, from the first step now.
        var start = world.Temporal.Starts[^1];
        Assert.Equal((failed, old, old, null), (start.RestartedFrom, start.WorkRunId, start.Restart!.RunId, start.Restart.StepId));
    }

    /// <summary>Both requests find the run not yet restarted; the second starts it while the first reads the branch protection.</summary>
    [Fact]
    public async Task Of_two_restarts_at_once_one_starts_and_the_other_is_refused()
    {
        var old = await StartAsync();
        await EndAsync(old);
        (HttpStatusCode Status, string Text) second = (default, "");
        codeHost.Reading = async () =>
        {
            codeHost.Reading = null;
            second = await RestartAsync(old, """{ "step_id": "look" }""");
            // The run it started has written its own record by the time the first request goes on.
            var run = (await world.Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = second.Text }, Ct)).Unwrap().Single();
            (await world.Records.AppendAsync(new RecordBatch([run with { Status = "running", UpdatedAt = DateTimeOffset.UtcNow }]), Ct)).Unwrap();
        };

        var first = await RestartAsync(old);

        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Equal((HttpStatusCode.BadRequest, $"run {old} was already restarted, as {second.Text}: restart that run"), first);
        Assert.Equal([old, second.Text], world.Temporal.Starts.Select(s => s.RunId));
        Assert.Equal("running", (await ShowAsync(second.Text)).Run.Status);
        var shown = await ShowAsync(old);
        Assert.Equal((second.Text, "refused: already restarted"), (shown.Run.RestartedAs, shown.Overrides[^1].Result));
    }

    [Fact]
    public async Task A_person_granted_steerer_on_the_run_may_restart_it()
    {
        var old = await StartAsync();
        await EndAsync(old);
        Assert.Equal(HttpStatusCode.Forbidden, (await RestartAsync(old, roles: "viewer")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{old}/grants",
            """{ "person": "ann", "role": "steerer", "reason": "eve is away" }""")).Status);

        Assert.Equal(HttpStatusCode.Created, (await RestartAsync(old, roles: "viewer")).Status);
    }

    [Fact]
    public async Task A_run_that_never_started_can_be_re_run_but_not_from_a_step()
    {
        world.Temporal.Down = true;
        await ApiWorld.PostAsync(world.As("eve", "steerer"), "runs", $$"""{ "template": "probe:templates/two", "repositories": ["{{Repo}}"] }""");
        world.Temporal.Down = false;
        var failed = (await world.Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string>(), Ct)).Unwrap().Single().RunId;

        Assert.Equal((HttpStatusCode.BadRequest, $"run {failed} ended before its first step: re-run it from the start"), await RestartAsync(failed, """{ "step_id": "look" }"""));
        Assert.Equal(HttpStatusCode.Created, (await RestartAsync(failed)).Status);
        Assert.Null(world.Temporal.Starts[^1].Restart);
    }

    [Fact]
    public async Task What_cannot_be_restarted_is_refused_and_starts_nothing()
    {
        var old = await StartAsync();
        Assert.Equal((HttpStatusCode.BadRequest, $"run {old} has not ended"), await RestartAsync(old));
        await EndAsync(old);
        Assert.Equal(HttpStatusCode.Forbidden, (await RestartAsync(old, roles: "viewer")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await RestartAsync(old, roles: "")).Status);
        Assert.Contains("'nope' is not a step", (await RestartAsync(old, """{ "step_id": "nope" }""")).Text);
        Assert.Contains("leave protected step check unrun", (await RestartAsync(old, """{ "step_id": "ship" }""")).Text);
        var now = DateTimeOffset.UtcNow;
        (await world.Records.AppendAsync(new RecordBatch(
        [
            new RunRecord("child", old, "probe:templates/two", "failed", "x", [Repo], false, now, null),
            new RunRecord("before", null, "probe:templates/two", "failed", "x", [Repo], false, now, null),
        ]), Ct)).Unwrap();
        // Past the protected check: asked to confirm it, by someone who may skip it, with a reason.
        var (asks, impact) = await RestartAsync(old, """{ "step_id": "ship", "reason": "checked by hand" }""");
        Assert.Equal((HttpStatusCode.Conflict, true), (asks, impact.Contains("skips=check", StringComparison.Ordinal)));
        const string confirmed = """{ "step_id": "ship", "reason": "checked by hand", "skips": ["check"] }""";
        Assert.Equal(HttpStatusCode.Forbidden, (await RestartAsync(old, confirmed)).Status);
        Assert.Contains($"was started by run {old}", (await RestartAsync("child")).Text);
        Assert.Contains("was started before runs could be restarted", (await RestartAsync("before")).Text);
        Assert.Single(world.Temporal.Starts);
    }

    [Fact]
    public async Task A_restart_on_an_unprotected_repository_asks_the_person_first()
    {
        var old = await StartAsync();
        await EndAsync(old);
        forge.Protect(new RepoRef(Repo), new BranchProtection("main", false, false, 0, []));

        var (asked, warning) = await RestartAsync(old);
        Assert.Equal(HttpStatusCode.Conflict, asked);
        Assert.Contains("has no branch protection", warning);
        Assert.Equal(HttpStatusCode.Created, (await RestartAsync(old, """{ "accept_unprotected": true }""")).Status);
        Assert.Equal([Repo], world.Temporal.Starts[^1].AcceptedUnprotected);
    }
}
