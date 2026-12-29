using System.Net;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// M7's first done-when: every run-time override of docs/05 section 5 has a test showing who may and who may not use it,
/// with the default roles, with <c>policy.overrides</c> changing them, and for the protected and beyond-ceiling variants.
/// The verified-by: an override is recorded and delivered with the authenticated actor, and a body that names an actor is
/// refused before anything is recorded (F8).
/// </summary>
public sealed class OverrideAuthorisationTests
{
    const string Run = "r1";

    static async Task<ApiWorld> WorldAsync(OrganisationConfig? organisation = null)
    {
        var world = new ApiWorld(organisation);
        await world.RunAsync(Run, "acme/api");
        await world.LockAsync(Run);
        await world.WaitAsync(Run, "gate-1", "gate", "ticket.spec_approval");
        await world.WaitAsync(Run, "merge-1", "gate", "ticket.merge_action", [Overrides.MergeAnyway]);
        await world.WaitAsync(Run, "question-1", "question", "ticket.question");
        await world.WaitAsync(Run, "intervention-1", "intervention", "ticket.escalation");
        await world.WaitAsync(Run, "patch-1", "patch_approval", "ticket.patch_approval");
        await world.WaitAsync(Run, "breakpoint-1", "breakpoint", "ticket.breakpoint");
        return world;
    }

    /// <summary>How each override key is asked for: its route and its body.</summary>
    static (string Path, string Body) Request(string key) => key switch
    {
        Overrides.Answer => ($"runs/{Run}/answers", """{ "wait_id": "gate-1", "outcome": "approved", "reason": "looks right" }"""),
        Overrides.AnswerQuestion => ($"runs/{Run}/answers", """{ "wait_id": "question-1", "outcome": "yes" }"""),
        Overrides.Recover => ($"runs/{Run}/answers", """{ "wait_id": "intervention-1", "action": "retry", "reason": "flaky" }"""),
        Overrides.MergeAnyway => ($"runs/{Run}/answers", """{ "wait_id": "merge-1", "outcome": "merge_anyway", "reason": "lint is broken" }"""),
        Overrides.Abort => ($"runs/{Run}/abort", """{ "reason": "stop" }"""),
        Overrides.Instruct => ($"runs/{Run}/overrides", """{ "key": "instruct", "step_id": "implement", "reason": "test", "change": { "text": "Keep the export to CSV" } }"""),
        _ => ($"runs/{Run}/overrides", $$"""{ "key": "{{key}}", "step_id": "implement", "reason": "test", "change": { "x": "1" } }"""),
    };

    /// <summary>
    /// Every key, a role that may use it by default and one that may not. Answers follow the approval rules: the engine's
    /// default for a decision or question is <c>approver</c>; a recovery is the <c>recover</c> override.
    /// </summary>
    [Theory]
    [InlineData(Overrides.Answer, "approver", "steerer")]
    [InlineData(Overrides.AnswerQuestion, "approver", "steerer")]
    [InlineData(Overrides.Recover, "steerer", "approver")]
    [InlineData(Overrides.Recover, "admin", "viewer")]
    [InlineData(Overrides.Breakpoint, "steerer", "approver")]
    [InlineData(Overrides.Skip, "steerer", "viewer")]
    [InlineData(Overrides.Amend, "steerer", "approver")]
    [InlineData(Overrides.ChangeRole, "admin", "steerer")]
    [InlineData(Overrides.GrantAttempts, "steerer", "approver")]
    [InlineData(Overrides.OverrideLibrary, "steerer", "viewer")]
    [InlineData(Overrides.Abort, "steerer", "approver")]
    [InlineData(Overrides.GoTo, "steerer", "approver")]
    [InlineData(Overrides.Replan, "steerer", "viewer")]
    [InlineData(Overrides.Instruct, "steerer", "approver")]
    [InlineData(Overrides.MergeAnyway, "admin", "steerer")]
    [InlineData(Overrides.MergeAnyway, "admin", "approver")]
    [InlineData(Overrides.RaiseWorkItems, "admin", "steerer")]
    public async Task Each_override_by_default_is_for_its_roles_only_and_records_the_authenticated_actor(string key, string may, string mayNot)
    {
        await using var world = await WorldAsync();
        var (path, body) = Request(key);

        var (refused, refusal) = await ApiWorld.PostAsync(world.As("pat", mayNot), path, body);
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Contains("pat may not", refusal, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));

        var (allowed, text) = await ApiWorld.PostAsync(world.As("lee", may), path, body);
        Assert.True(allowed == HttpStatusCode.OK, text);
        var delivered = Assert.Single(world.Temporal.Updates);
        Assert.Equal(Run, delivered.WorkflowId);
        // F8: the record and the delivered update carry the authenticated actor.
        Assert.Equal("lee", delivered.Argument switch
        {
            AnswerArgs a => a.Actor,
            AbortArgs a => a.Actor,
            OverrideArgs a => a.Actor,
            _ => throw new InvalidOperationException($"unexpected {delivered.Argument}"),
        });
        var actors = (await world.QueryAsync<AnswerRecord>(Queries.Answers, Run)).Select(a => a.Actor)
            .Concat((await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run)).Select(o => o.Actor)).ToList();
        Assert.NotEmpty(actors);
        Assert.All(actors, a => Assert.Equal("lee", a));
    }

    /// <summary>A restart is its own route and starts a run instead of reaching one: its roles are asked first, and the run here has not ended.</summary>
    [Theory]
    [InlineData(Overrides.Restart, "steerer", "approver")]
    public async Task A_restart_by_default_is_for_its_roles_only(string key, string may, string mayNot)
    {
        await using var world = await WorldAsync();
        var path = $"runs/{Run}/{key}";

        var (refused, refusal) = await ApiWorld.PostAsync(world.As("pat", mayNot), path, "{}");
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Contains("pat may not", refusal, StringComparison.Ordinal);
        var (allowed, text) = await ApiWorld.PostAsync(world.As("lee", may), path, "{}");
        Assert.Equal(HttpStatusCode.BadRequest, allowed);
        Assert.Contains("has not ended", text, StringComparison.Ordinal);
    }

    /// <summary>docs/05 section 3.3: an administrator may answer whatever people role the rule names, here through the API's own check.</summary>
    [Theory]
    [InlineData("viewer")]
    [InlineData("approver")]
    [InlineData("steerer")]
    [InlineData("admin")]
    public async Task An_administrator_answers_a_decision_whichever_role_its_rule_names(string role)
    {
        var policy = new PolicyConfig([new ApprovalRule("*", [role], 1, false, new Cap<bool>(false, false))], null, null, null, null);
        await using var world = await WorldAsync(new OrganisationConfig("acme", [], policy, ""));
        var (path, body) = Request(Overrides.Answer);

        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin"), path, body);

        Assert.True(status == HttpStatusCode.OK, text);
        Assert.Equal("ada", Assert.IsType<AnswerArgs>(Assert.Single(world.Temporal.Updates).Argument).Actor);
    }

    /// <summary>docs/05 section 3.3: with <c>admin_includes_approver</c> false, an administrator needs the approver role as well; steering is unchanged.</summary>
    [Fact]
    public async Task An_organisation_may_keep_administrators_from_answering()
    {
        var policy = new PolicyConfig([], null, null, null, null) { AdminIncludesApprover = false };
        await using var world = await WorldAsync(new OrganisationConfig("acme", [], policy, ""));
        var (path, body) = Request(Overrides.Answer);

        var (refused, refusal) = await ApiWorld.PostAsync(world.As("ada", "admin"), path, body);
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.EndsWith("it needs one of the roles approver\"}", refusal, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), Request(Overrides.Skip).Path, Request(Overrides.Skip).Body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("lee", "admin,approver"), path, body)).Status);
    }

    /// <summary>F8: a body cannot name the actor. Naming one is a property no request record has, refused before anything is recorded or sent.</summary>
    [Theory]
    [InlineData(Overrides.Answer)]
    [InlineData(Overrides.Recover)]
    [InlineData(Overrides.Abort)]
    [InlineData(Overrides.Skip)]
    public async Task A_body_that_names_an_actor_is_refused_and_nothing_is_recorded(string key)
    {
        await using var world = await WorldAsync();
        var (path, body) = Request(key);

        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin"), path, """{ "actor": "mallory",""" + body[1..]);

        Assert.Equal((HttpStatusCode.BadRequest, true, true), (status, text.Contains("actor", StringComparison.Ordinal), text.Contains("could not be mapped", StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    /// <summary>
    /// Done-when 1, mechanically: the theories above between them give every key of the catalogue (docs/05 section 5)
    /// a role that may and one that may not use it, and each variant its base key; and each row's roles agree with the
    /// catalogue's defaults. A key added to the catalogue without a row fails here.
    /// </summary>
    [Fact]
    public void Every_key_of_the_override_catalogue_has_a_may_and_a_may_not_test()
    {
        static IEnumerable<string[]> Rows(string method) =>
            typeof(OverrideAuthorisationTests).GetMethod(method)!.GetCustomAttributes(typeof(InlineDataAttribute), false).Cast<InlineDataAttribute>().Select(a => a.Data.Cast<string>().ToArray());

        var keys = Rows(nameof(Each_override_by_default_is_for_its_roles_only_and_records_the_authenticated_actor))
            .Concat(Rows(nameof(A_restart_by_default_is_for_its_roles_only))).ToList();
        var variants = Rows(nameof(A_steerer_holds_no_variant_and_an_administrator_holds_it)).ToList();
        var baseKeys = Overrides.DefaultRoles.Keys.Except(Overrides.Variants.Values.SelectMany(v => v)).ToHashSet();
        Assert.Equal(baseKeys.Order(StringComparer.Ordinal), keys.Select(r => r[0]).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(Overrides.Variants.SelectMany(kv => kv.Value.Select(v => (kv.Key, v))).Order(), variants.Select(r => (r[0], r[1])).Order());
        Assert.Equal(Overrides.DefaultRoles.Count, baseKeys.Count + variants.Count);
        var defaults = new PolicyConfig([], null, null, null, null);
        foreach (var row in keys.Where(r => r[0] is not (Overrides.Answer or Overrides.AnswerQuestion)))
        {
            var roles = Overrides.RolesFor(row[0], new Dictionary<string, IReadOnlyList<string>>());
            Assert.True(PeopleRoles.Expand([row[1]], defaults).Intersect(roles).Any(), $"{row[0]}: {row[1]} may not use it by default");
            Assert.False(PeopleRoles.Expand([row[2]], defaults).Intersect(roles).Any(), $"{row[0]}: {row[2]} may use it by default");
        }
    }

    [Theory]
    [InlineData(Overrides.Skip, Overrides.SkipProtected)]
    [InlineData(Overrides.Amend, Overrides.AmendProtected)]
    [InlineData(Overrides.OverrideLibrary, Overrides.OverrideLibraryProtected)]
    [InlineData(Overrides.GrantAttempts, Overrides.GrantAttemptsBeyond)]
    [InlineData(Overrides.Instruct, Overrides.InstructProtected)]
    public async Task A_steerer_holds_no_variant_and_an_administrator_holds_it(string key, string variant)
    {
        await using var world = await WorldAsync();
        var (path, body) = Request(key);

        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer"), path, body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), path, body)).Status);

        var args = world.Temporal.Updates.Select(u => (OverrideArgs)u.Argument!).ToList();
        Assert.Equal((RunWorkflowNames.Override, key), (world.Temporal.Updates[0].Update, args[0].Key));
        Assert.Empty(args[0].Variants!);
        Assert.Equal([variant], args[1].Variants);
    }

    [Fact]
    public async Task Granting_attempts_at_an_intervention_goes_beyond_the_hard_ceiling_only_for_an_administrator()
    {
        await using var world = await WorldAsync();
        const string body = """{ "wait_id": "intervention-1", "action": "grant_attempts", "attempts": 50, "reason": "nearly there" }""";

        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("al", "approver"), $"runs/{Run}/answers", body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/answers", body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/answers", body)).Status);

        var args = world.Temporal.Updates.Select(u => (AnswerArgs)u.Argument!).ToList();
        Assert.Equal([false, true], args.Select(a => a.BeyondHardCeiling));
    }

    [Fact]
    public async Task Policy_overrides_change_who_may_use_a_key_and_its_variant()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null)
        {
            Overrides = new Dictionary<string, IReadOnlyList<string>>
            {
                [Overrides.Skip] = ["admin"],
                [Overrides.AmendProtected] = ["steerer"],
                [Overrides.ChangeRole] = ["steerer"],
                [Overrides.Abort] = ["admin"],
                [Overrides.Recover] = ["approver"],
            },
        }, "");
        await using var world = await WorldAsync(organisation);

        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("sam", "steerer"), Request(Overrides.Skip).Path, Request(Overrides.Skip).Body)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("sam", "steerer"), Request(Overrides.Abort).Path, Request(Overrides.Abort).Body)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("sam", "steerer"), Request(Overrides.Recover).Path, Request(Overrides.Recover).Body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("al", "approver"), Request(Overrides.Recover).Path, Request(Overrides.Recover).Body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer"), Request(Overrides.ChangeRole).Path, Request(Overrides.ChangeRole).Body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer"), Request(Overrides.Amend).Path, Request(Overrides.Amend).Body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), Request(Overrides.Skip).Path, Request(Overrides.Skip).Body)).Status);

        var amend = world.Temporal.Updates.Select(u => u.Argument).OfType<OverrideArgs>().Single(a => a.Key == Overrides.Amend);
        Assert.Equal([Overrides.AmendProtected], amend.Variants);
    }

    [Fact]
    public async Task A_team_adds_holders_for_its_own_runs_and_never_takes_the_organisations_away()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "")
        {
            Roles = new Dictionary<string, PeopleRoleConfig> { ["steerer"] = new(["leads"]), ["approver"] = new(["leads"]) },
            Teams = new Dictionary<string, TeamConfig>
            {
                ["payments"] = new("payments", ["acme/payments-*"], [], new Dictionary<string, PeopleRoleConfig> { ["steerer"] = new(["payments-leads"]) }),
            },
        };
        await using var world = new ApiWorld(organisation);
        await world.RunAsync("web", "acme/web");
        await world.RunAsync("pay", "acme/payments-api");
        const string body = """{ "key": "breakpoint", "step_id": "implement", "reason": "look", "change": { "set": "true" } }""";

        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("lee", groups: "leads"), "runs/web/overrides", body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("lee", groups: "leads"), "runs/pay/overrides", body)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("pia", groups: "payments-leads"), "runs/pay/overrides", body)).Status);
        // Reading needs viewer, which a steerer holds; a person with no role in the scope does not see the run.
        using var response = await world.As("pia", groups: "payments-leads").GetAsync("runs", TestContext.Current.CancellationToken);
        var listed = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"pay\"", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("\"web\"", listed, StringComparison.Ordinal);
    }

    /// <summary>
    /// A write route answers a caller who does not view the run as it answers for a run that does not exist (404), as the
    /// read routes do, so it does not reveal that the run exists.
    /// </summary>
    [Fact]
    public async Task A_caller_who_does_not_view_the_run_is_told_it_does_not_exist_on_every_write_route()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "")
        {
            Teams = new Dictionary<string, TeamConfig>
            {
                ["payments"] = new("payments", ["acme/payments-*"], [], new Dictionary<string, PeopleRoleConfig> { ["admin"] = new(["payments-leads"]) }),
            },
        };
        await using var world = new ApiWorld(organisation);
        await world.RunAsync("web", "acme/web");
        await world.WaitAsync("web", "w1", "gate", "ticket.spec_approval");
        var pia = world.As("pia", groups: "payments-leads");

        foreach (var run in new[] { "web", "none" })
        {
            var answer = await ApiWorld.PostAsync(pia, $"runs/{run}/answers", """{ "wait_id": "w1", "outcome": "approved", "reason": "r" }""");
            var abort = await ApiWorld.PostAsync(pia, $"runs/{run}/abort", """{ "reason": "r" }""");
            var @override = await ApiWorld.PostAsync(pia, $"runs/{run}/overrides", """{ "key": "breakpoint", "step_id": "implement", "reason": "r", "change": { "set": "true" } }""");
            Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound), (answer.Status, abort.Status, @override.Status));
        }

        Assert.Empty(world.Temporal.Updates);
    }

    [Fact]
    public async Task Starting_a_run_needs_a_steerer_and_a_run_may_not_span_two_teams()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "")
        {
            Teams = new Dictionary<string, TeamConfig>
            {
                ["misc"] = new("misc", ["acme/misc"], [], new Dictionary<string, PeopleRoleConfig>()),
                ["pay"] = new("pay", ["acme/pay*"], [new ApprovalRule("*.merge_action", [], 3, false, new Cap<bool>(false, false))], new Dictionary<string, PeopleRoleConfig>()),
            },
        };
        await using var world = new ApiWorld(organisation);
        const string template = """{ "template": "std:templates/ticket_delivery", "repositories": [REPOS] }""";

        var (viewer, refusal) = await ApiWorld.PostAsync(world.As("vic", "viewer"), "runs", template.Replace("REPOS", "\"acme/web\"", StringComparison.Ordinal));
        Assert.Equal((HttpStatusCode.Forbidden, true), (viewer, refusal.Contains("vic may not start a run", StringComparison.Ordinal)));
        // Adding a repository of a looser team must not move the run out of pay's scope (LOG 217): refused before anything starts.
        var (spanning, why) = await ApiWorld.PostAsync(world.As("sam", "steerer"), "runs", template.Replace("REPOS", "\"acme/misc\", \"acme/pay\"", StringComparison.Ordinal));
        Assert.Equal((HttpStatusCode.BadRequest, true), (spanning, why.Contains("belong to more than one team (misc, pay)", StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
    }

    [Fact]
    public async Task Granting_attempts_at_an_intervention_needs_recover_and_grant_attempts()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null)
        {
            Overrides = new Dictionary<string, IReadOnlyList<string>> { [Overrides.Recover] = ["admin"], [Overrides.GrantAttempts] = ["steerer"] },
        }, "");
        await using var world = await WorldAsync(organisation);
        const string grant = """{ "wait_id": "intervention-1", "action": "grant_attempts", "attempts": 1, "reason": "one more" }""";

        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/answers", grant)).Status);
        var noGrant = organisation with { Policy = organisation.Policy with { Overrides = new Dictionary<string, IReadOnlyList<string>> { [Overrides.GrantAttempts] = ["approver"] } } };
        await using var other = await WorldAsync(noGrant);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(other.As("sam", "steerer"), $"runs/{Run}/answers", grant)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(other.As("sam", "steerer"), $"runs/{Run}/answers",
            """{ "wait_id": "intervention-1", "action": "retry", "reason": "flaky" }""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/answers", grant)).Status);
    }

    [Theory]
    [InlineData("overrides", """{ "key": "go_to", "step_id": "raise_pr", "reason": "r", "change": { "skips": "verify" } }""")]
    [InlineData("overrides", """{ "key": "replan", "step_id": "plan", "reason": "r", "change": { "skips": " verify " } }""")]
    [InlineData("answers", """{ "wait_id": "intervention-1", "action": "go_to", "step_id": "raise_pr", "reason": "r", "skips": ["verify"] }""")]
    public async Task Leaving_a_protected_step_unrun_is_confirmed_only_by_who_may_skip_one(string route, string body)
    {
        await using var world = await WorldAsync();
        var (status, text) = await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/{route}", body);
        Assert.Equal((HttpStatusCode.Forbidden, true), (status, text.Contains("leave protected steps unrun (skip_protected)", StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/{route}", body)).Status);

        // skip_protected without skip skips nothing today, so it does not here.
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "");
        await using var other = await WorldAsync(organisation with { Policy = organisation.Policy with { Overrides = new Dictionary<string, IReadOnlyList<string>> { [Overrides.Skip] = ["admin"], [Overrides.SkipProtected] = ["steerer"] } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(other.As("sam", "steerer"), $"runs/{Run}/{route}", body)).Status);
    }

    [Theory]
    [InlineData("""{ "key": "answer", "reason": "r" }""", "is not made here")]
    [InlineData("""{ "key": "abort", "reason": "r" }""", "is not made here")]
    [InlineData("""{ "key": "skip_protected", "reason": "r" }""", "key must be one of")]
    [InlineData("""{ "key": "launch", "reason": "r" }""", "key must be one of")]
    [InlineData("""{ "key": "skip", "reason": "r", "change": "x" }""", "the body is not a valid request")]
    [InlineData("""{ "key": "skip", "reason": "r", "change": { "n": 2 } }""", "the body is not a valid request")]
    [InlineData("""{ "reason": "r" }""", "missing required properties")]
    public async Task A_malformed_override_is_refused_before_anything_is_recorded(string body, string message)
    {
        await using var world = await WorldAsync();
        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/overrides", body);
        Assert.Equal((HttpStatusCode.BadRequest, true), (status, text.Contains(message, StringComparison.Ordinal)));
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    [Fact]
    public async Task An_override_is_recorded_before_and_after_delivery_with_its_reason_and_change()
    {
        await using var world = await WorldAsync();
        world.Temporal.Reply = "skipped";
        var (status, _) = await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/overrides",
            """{ "key": "skip", "step_id": "verify", "reason": "flaky", "change": { "outcome": "passed", "n": "2" } }""");

        Assert.Equal(HttpStatusCode.OK, status);
        var records = await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run);
        Assert.Equal(["sent", "skipped"], records.Select(r => r.Result));
        Assert.All(records, r => Assert.Equal(("skip", "sam", "flaky", "verify"), (r.Key, r.Actor, r.Reason, r.StepId)));
        Assert.Equal(new Dictionary<string, string> { ["outcome"] = "passed", ["n"] = "2" }, records[0].Change);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "reason": " " """)]
    public async Task An_override_needs_no_reason_and_is_recorded_with_none(string reason)
    {
        // LOG 502: steering is not a rejection; no reason is invented for one given without.
        await using var world = await WorldAsync();
        var (status, text) = await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/overrides",
            $$"""{ "key": "skip", "step_id": "verify", "change": { "outcome": "passed" }{{reason}} }""");

        Assert.True(status == HttpStatusCode.OK, text);
        Assert.Null(((OverrideArgs)Assert.Single(world.Temporal.Updates).Argument!).Reason);
        Assert.All(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run), r => Assert.Null(r.Reason));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "reason": " " """)]
    public async Task A_library_override_without_a_reason_is_refused_and_nothing_is_recorded(string reason)
    {
        // LOG 502: a library override is privileged; its reason is its audit trail.
        await using var world = await WorldAsync();
        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/overrides",
            $$"""{ "key": "override_library", "change": { "item": "std:tasks/plan_ticket", "with": "plan it" }{{reason}} }""");

        Assert.Equal((HttpStatusCode.BadRequest, true), (status, text.Contains("reason is required", StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
    }

    [Fact]
    public async Task Raising_the_work_item_limit_needs_a_reason_and_the_root_run_and_the_engines_own_actor_may_not()
    {
        await using var world = await WorldAsync();
        await world.Records.AppendAsync(new RecordBatch([new RunRecord("kid", Run, "std:templates/ticket_delivery", "running", "x", ["acme/api"], false, DateTimeOffset.UtcNow, null)]),
            TestContext.Current.CancellationToken);
        const string raise = """{ "key": "raise_work_items", "reason": "two more tickets", "change": { "work_items": "2" } }""";

        var (unexplained, why) = await ApiWorld.PostAsync(world.As("ada", "admin"), $"runs/{Run}/overrides", """{ "key": "raise_work_items", "change": { "work_items": "2" } }""");
        var (child, root) = await ApiWorld.PostAsync(world.As("ada", "admin"), "runs/kid/overrides", raise);
        var (automatic, _) = await ApiWorld.PostAsync(world.As(PeopleRoles.PolicyActor, "admin"), $"runs/{Run}/overrides", raise);

        Assert.Equal((HttpStatusCode.BadRequest, true), (unexplained, why.Contains("reason is required", StringComparison.Ordinal)));
        Assert.Equal((HttpStatusCode.Conflict, true), (child, root.Contains($"kid is a child of {Run}", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.Forbidden, automatic);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, "kid"));
    }

    /// <summary>Going to a step and re-planning cancel the work in flight (plan s1.2): a reason is required, and one given is delivered.</summary>
    [Theory]
    [InlineData("go_to", "")]
    [InlineData("go_to", """, "reason": " " """)]
    [InlineData("replan", "")]
    public async Task Going_to_a_step_or_re_planning_without_a_reason_is_refused_and_nothing_is_recorded(string key, string reason)
    {
        await using var world = await WorldAsync();
        var steerer = world.As("sam", "steerer");

        var (status, text) = await ApiWorld.PostAsync(steerer, $"runs/{Run}/overrides", $$"""{ "key": "{{key}}", "step_id": "plan.plan"{{reason}} }""");

        Assert.Equal((HttpStatusCode.BadRequest, true), (status, text.Contains("reason is required", StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));

        var (given, _) = await ApiWorld.PostAsync(steerer, $"runs/{Run}/overrides", $$"""{ "key": "{{key}}", "step_id": "plan.plan", "reason": "the plan missed the API" }""");

        Assert.Equal(HttpStatusCode.OK, given);
        Assert.Equal("the plan missed the API", ((OverrideArgs)Assert.Single(world.Temporal.Updates).Argument!).Reason);
    }

    /// <summary>An instruction is required and at most 4,096 bytes of UTF-8 text, as a reason is; one of exactly that size is delivered.</summary>
    [Theory]
    [InlineData("""{ }""", "change.text is required")]
    [InlineData("""{ "text": "  " }""", "change.text is required")]
    [InlineData(null, "change.text may be at most 4096 bytes")]
    public async Task An_instruction_that_is_missing_blank_or_too_long_is_refused_and_nothing_is_recorded(string? change, string refusal)
    {
        await using var world = await WorldAsync();
        var steerer = world.As("sam", "steerer");
        // 4,097 bytes: a two-byte character makes the text one byte too long.
        change ??= $$"""{ "text": "{{new string('a', 4095)}}é" }""";

        var (status, text) = await ApiWorld.PostAsync(steerer, $"runs/{Run}/overrides", $$"""{ "key": "instruct", "step_id": "implement", "change": {{change}} }""");

        Assert.Equal((HttpStatusCode.BadRequest, true), (status, text.Contains(refusal, StringComparison.Ordinal)));
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<OverrideRecord>(Queries.Overrides, Run));

        var (exact, _) = await ApiWorld.PostAsync(steerer, $"runs/{Run}/overrides",
            $$"""{ "key": "instruct", "step_id": "implement", "change": { "text": "{{new string('a', 4094)}}é" } }""");

        Assert.Equal(HttpStatusCode.OK, exact);
    }
}
