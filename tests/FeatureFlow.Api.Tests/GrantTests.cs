using System.Net;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// <c>POST /runs/{id}/grants</c> (docs/05 section 3.4): an administrator gives a person a role on one run and withdraws it;
/// every permission check on that run, and on no other, reads it at once; and it is recorded with who, what and why.
/// </summary>
public sealed class GrantTests
{
    const string Run = "r1";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<ApiWorld> WorldAsync(PolicyConfig? policy = null)
    {
        var world = new ApiWorld(new OrganisationConfig("acme", [], policy ?? new PolicyConfig([], null, null, null, null), ""));
        foreach (var run in new[] { Run, "r2" })
        {
            await world.RunAsync(run, "acme/api");
            await world.LockAsync(run);
            await world.WaitAsync(run, "gate-1", "gate", "ticket.spec_approval");
        }

        return world;
    }

    static string Body(string person, string role, bool withdraw = false, string reason = "ann is away") =>
        JsonSerializer.Serialize(new GrantRequest(person, role, reason, withdraw), ApiJson.Options);

    static async Task<HttpStatusCode> GrantAsync(ApiWorld world, string person, string role, bool withdraw = false) =>
        (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/grants", Body(person, role, withdraw))).Status;

    static async Task<HttpStatusCode> AnswerAsync(HttpClient http, string run) =>
        (await ApiWorld.PostAsync(http, $"runs/{run}/answers", """{ "wait_id": "gate-1", "outcome": "approved" }""")).Status;

    static async Task<T> GetAsync<T>(HttpClient http, string path)
    {
        using var response = await http.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(Ct), ApiJson.Options)!;
    }

    /// <summary>A person with no role at all sees and answers the run once granted <c>approver</c> on it, not another run, and neither once it is withdrawn.</summary>
    [Fact]
    public async Task A_grant_applies_at_once_on_its_run_only_and_a_withdrawal_ends_it()
    {
        await using var world = await WorldAsync();
        var bob = world.As("bob");
        Assert.Equal(HttpStatusCode.NotFound, await AnswerAsync(bob, Run));

        Assert.Equal(HttpStatusCode.OK, await GrantAsync(world, "bob", "approver"));

        Assert.True(Assert.Single((await GetAsync<RunDetail>(bob, $"runs/{Run}")).Waits).CanAnswer);
        Assert.Equal(Run, Assert.Single((await GetAsync<AttentionList>(bob, "attention")).Waits).Run.RunId);
        Assert.Equal(Run, Assert.Single((await GetAsync<RunList>(bob, "runs")).Runs).RunId);
        Assert.Equal(HttpStatusCode.OK, await AnswerAsync(bob, Run));
        Assert.Equal(HttpStatusCode.NotFound, await AnswerAsync(bob, "r2"));
        // An approver does not steer, and the grant is bob's alone.
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(bob, $"runs/{Run}/abort", """{ "reason": "stop" }""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, await AnswerAsync(world.As("Bob"), Run));

        Assert.Equal(HttpStatusCode.OK, await GrantAsync(world, "bob", "approver", withdraw: true));

        Assert.Empty((await GetAsync<AttentionList>(bob, "attention")).Waits);
        Assert.Equal(HttpStatusCode.NotFound, await AnswerAsync(bob, Run));
        Assert.Equal(HttpStatusCode.OK, await GrantAsync(world, "bob", "approver"));
        Assert.Equal(HttpStatusCode.OK, await AnswerAsync(bob, Run));
    }

    [Fact]
    public async Task A_granted_steerer_uses_overrides_and_the_run_and_its_policy_say_so()
    {
        await using var world = await WorldAsync();
        var vic = world.As("vic", "viewer");
        Assert.Empty((await GetAsync<RunDetail>(vic, $"runs/{Run}")).OverridesAllowed);

        Assert.Equal(HttpStatusCode.OK, await GrantAsync(world, "vic", "steerer"));

        var allowed = (await GetAsync<RunDetail>(vic, $"runs/{Run}")).OverridesAllowed;
        Assert.Contains(Overrides.Abort, allowed);
        Assert.DoesNotContain("grant_role", allowed);
        Assert.True((await GetAsync<RunPolicyView>(vic, $"runs/{Run}/policy")).Overrides.Single(o => o.Key == Overrides.Abort).Yours);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(vic, $"runs/{Run}/abort", """{ "reason": "stop" }""")).Status);
        Assert.Contains("grant_role", (await GetAsync<RunDetail>(world.As("ada", "admin"), $"runs/{Run}")).OverridesAllowed);
    }

    [Fact]
    public async Task A_grant_and_its_withdrawal_are_in_the_runs_history_with_who_what_and_why()
    {
        await using var world = await WorldAsync();
        await GrantAsync(world, "bob", "approver");
        await ApiWorld.PostAsync(world.As("abe", "admin"), $"runs/{Run}/grants", Body("bob", "approver", withdraw: true, reason: "ann is back"));

        var history = (await GetAsync<RunDetail>(world.As("vic", "viewer"), $"runs/{Run}")).Overrides;

        Assert.Equal([("ada", "ann is away", "true", "granted"), ("abe", "ann is back", "false", "withdrawn")],
            history.Select(o => (o.Actor, o.Reason!, o.Change["set"], o.Result)));
        Assert.All(history, o => Assert.Equal(("grant_role", "bob", "approver"), (o.Key, o.Change["person"], o.Change["role"])));
        // The run's workflow is not told: the API checks who may act.
        Assert.Empty(world.Temporal.Updates);
    }

    /// <summary>Only an administrator, by configuration, grants or withdraws: not a granted person, the actor of automatic answers, or a chat button.</summary>
    [Theory]
    [InlineData("sam", "viewer,approver,steerer", null)]
    [InlineData("policy", "admin", null)]
    [InlineData("ada", "admin", CallerChannels.Chat)]
    public async Task Anyone_but_an_administrator_is_refused_and_nothing_is_recorded(string person, string roles, string? channel)
    {
        await using var world = await WorldAsync(new PolicyConfig([], null, null, null, null)
        {
            // Not a key of the catalogue, so an organisation cannot give it to another role either.
            Overrides = new Dictionary<string, IReadOnlyList<string>> { ["grant_role"] = ["steerer"] },
        });
        foreach (var withdraw in new[] { false, true })
            Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As(person, roles, channel: channel), $"runs/{Run}/grants", Body("bob", "viewer", withdraw))).Status);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/overrides", """{ "key": "grant_role", "change": { "person": "bob", "role": "admin", "set": "true" } }""")).Status);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    /// <summary>An agent has no credential for the API, and the one name the engine answers with is refused; <c>admin</c> is never granted.</summary>
    [Theory]
    [InlineData("policy", "approver", "automatic answers", 400)]
    [InlineData("bob", "admin", "role must be one of", 400)]
    [InlineData("bob", "implementer", "role must be one of", 400)]
    [InlineData(" ", "approver", "person is required", 400)]
    [InlineData("ada", "approver", "themselves", 403)]
    public async Task A_grant_to_no_person_of_admin_or_to_oneself_is_refused_and_not_recorded(string person, string role, string why, int status)
    {
        await using var world = await WorldAsync();
        var (refused, text) = await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/grants", Body(person, role));

        Assert.Equal(status, (int)refused);
        Assert.Contains(why, text, StringComparison.Ordinal);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    [Fact]
    public async Task A_grant_needs_a_reason_and_a_withdrawal_a_grant()
    {
        await using var world = await WorldAsync();
        var ada = world.As("ada", "admin");

        var (noReason, text) = await ApiWorld.PostAsync(ada, $"runs/{Run}/grants", Body("bob", "viewer", reason: " "));
        Assert.Equal(HttpStatusCode.BadRequest, noReason);
        Assert.Contains("reason is required", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, await GrantAsync(world, "bob", "viewer", withdraw: true));
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    /// <summary>An open <c>GET /events</c> stream sends the run's changes from the grant on, and none from the withdrawal on.</summary>
    [Fact]
    public async Task An_open_event_stream_follows_a_grant_and_its_withdrawal()
    {
        await using var world = await WorldAsync();
        await world.Feed.PollAsync(Ct);
        await using var stream = await EventsTests.EventStream.OpenAsync(world.As("bob"));

        await GrantAsync(world, "bob", "viewer");
        await world.Feed.PollAsync(Ct);
        Assert.Equal(("run_changed", Run), await NextAsync());

        await GrantAsync(world, "bob", "viewer", withdraw: true);
        await world.WaitAsync(Run, "gate-2", "gate", "ticket.spec_approval");
        await world.Feed.PollAsync(Ct);
        // The next frame is a heartbeat, not the withdrawal's or the wait's. It also shows that the stream has handled both:
        // it reads the grants as it handles a change, so a second grant made before that would let them through.
        world.Time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(": ping", (await stream.NextAsync()).Raw);
        await GrantAsync(world, "bob", "viewer");
        await world.WaitAsync(Run, "gate-3", "gate", "ticket.spec_approval");
        await world.Feed.PollAsync(Ct);
        Assert.Equal(("run_changed", Run), await NextAsync());
        var opened = await stream.NextAsync();
        Assert.Equal(("wait_opened", "gate-3"), (opened.Event, opened.Data!.WaitId));

        async Task<(string?, string)> NextAsync()
        {
            var frame = await stream.NextAsync();
            return (frame.Event, frame.Data!.RunId);
        }
    }
}
