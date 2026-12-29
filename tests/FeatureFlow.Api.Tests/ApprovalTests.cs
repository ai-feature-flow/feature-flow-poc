using System.Net;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// Approval rules at the moment of answering (docs/05 sections 3.2 and 4): the first matching rule wins over the library's
/// default; <c>min_count</c> distinct people must answer the same way before the answer is delivered; <c>from_chat</c>; and
/// the actor <c>policy</c> is never a person (F8, docs/04 section 4.2).
/// </summary>
public sealed class ApprovalTests
{
    const string Run = "r1";

    static readonly string Std = Path.Combine(Repository.Root, "library", "std");

    static OrganisationConfig Organisation(params ApprovalRule[] rules) =>
        new("acme", [new LibrarySourceConfig("std", "directory", Std)], new PolicyConfig(rules, null, null, null, null), "");

    static ApprovalRule Rule(string match, long minCount = 1, bool fromChat = false, params string[] roles) =>
        new(match, roles.Length == 0 ? ["approver"] : roles, minCount, fromChat, new Cap<bool>(false, false));

    static async Task<ApiWorld> WorldAsync(OrganisationConfig organisation, string type = "ticket.spec_approval", string kind = "gate", params string[] reasonRequired)
    {
        var world = new ApiWorld(organisation);
        await world.RunAsync(Run, "acme/api");
        await world.LockAsync(Run);
        await world.WaitAsync(Run, "w1", kind, type, reasonRequired);
        return world;
    }

    static Task<(HttpStatusCode Status, string Body)> AnswerAsync(HttpClient http, string outcome = "approved", string reason = "looks right") =>
        ApiWorld.PostAsync(http, $"runs/{Run}/answers", $$"""{ "wait_id": "w1", "outcome": "{{outcome}}", "reason": "{{reason}}" }""");

    /// <summary>A reason is needed only where the choice routes the step as a failure (the wait's <c>reason_required</c>), and for an abort (LOG 502).</summary>
    [Theory]
    [InlineData("gate", "ticket.spec_approval", "rejected", """ "outcome": "rejected" """, "")]
    [InlineData("gate", "ticket.spec_approval", "rejected", """ "outcome": "rejected" """, """, "reason": "  " """)]
    [InlineData("gate", "ticket.merge_action", "reject", """ "outcome": "reject" """, "")]
    [InlineData("gate", "ticket.merge_action", "merge_anyway", """ "outcome": "merge_anyway" """, "")]
    [InlineData("intervention", "ticket.escalation", "end", """ "action": "end", "status": "failed" """, "")]
    [InlineData("intervention", "ticket.escalation", "end", """ "action": "end", "status": "failed" """, """, "reason": "" """)]
    [InlineData("breakpoint", "ticket.breakpoint", "end", """ "action": "end", "status": "failed" """, "")]
    public async Task A_rejection_or_ending_the_run_without_a_reason_is_refused_and_nothing_is_recorded(string kind, string type, string required, string answer, string reason)
    {
        await using var world = await WorldAsync(Organisation(Rule("*")), type, kind, required);
        var (status, text) = await ApiWorld.PostAsync(world.As("ann", "approver,steerer,admin"), $"runs/{Run}/answers", $$"""{ "wait_id": "w1", {{answer}}{{reason}} }""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("reason is required", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
    }

    /// <summary>
    /// At an intervention the engine acts on the action. An outcome beside it must not be what the role and reason checks
    /// judge: a grant needs <c>grant_attempts</c>, and ending the run a reason.
    /// </summary>
    [Theory]
    [InlineData("grant_attempts", """, "attempts": 2, "reason": "more" """)]
    [InlineData("end", """, "status": "failed" """)]
    public async Task An_answer_that_gives_both_an_outcome_and_an_action_is_refused_and_nothing_is_recorded(string action, string rest)
    {
        var organisation = Organisation(Rule("*"));
        organisation = organisation with { Policy = organisation.Policy with { Overrides = new Dictionary<string, IReadOnlyList<string>> { [Overrides.GrantAttempts] = ["admin"] } } };
        await using var world = await WorldAsync(organisation, "ticket.escalation", "intervention", "end");
        var (status, text) = await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/answers", $$"""{ "wait_id": "w1", "outcome": "retry", "action": "{{action}}"{{rest}} }""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("an outcome or an action, not both", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "reason": "  " """)]
    public async Task An_abort_without_a_reason_is_refused_and_nothing_is_recorded(string reason)
    {
        await using var world = await WorldAsync(Organisation(Rule("*")));
        var (abort, abortText) = await ApiWorld.PostAsync(world.As("ann", "approver,steerer,admin"), $"runs/{Run}/abort", $$"""{ "close_pull_requests": false{{reason}} }""");

        Assert.Equal(HttpStatusCode.BadRequest, abort);
        // An abort's reason is a required property, so a body without one is not a valid request; a blank one is refused by the rule.
        Assert.Matches("reason is required|missing required properties.*reason", abortText);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
    }

    [Theory]
    [InlineData("gate", "ticket.spec_approval", "rejected", """ "outcome": "approved" """)]
    [InlineData("gate", "ticket.merge_action", "reject", """ "outcome": "approve" """)]
    [InlineData("patch_approval", "ticket.patch_approval", null, """ "action": "reject" """)]
    [InlineData("breakpoint", "ticket.breakpoint", "end", """ "action": "continue" """)]
    [InlineData("intervention", "ticket.escalation", "end", """ "action": "retry" """)]
    public async Task Any_other_answer_needs_no_reason_and_is_recorded_with_none(string kind, string type, string? required, string answer)
    {
        await using var world = await WorldAsync(Organisation(Rule("*")), type, kind, required is null ? [] : [required]);
        var (status, text) = await ApiWorld.PostAsync(world.As("ann", "approver,steerer,admin"), $"runs/{Run}/answers", $$"""{ "wait_id": "w1", {{answer}}, "reason": " " }""");

        Assert.True(status == HttpStatusCode.OK, text);
        Assert.Null(((AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!).Reason);
        Assert.All(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run), a => Assert.Null(a.Reason));
    }

    [Fact]
    public async Task An_agents_question_is_answered_by_its_text_alone()
    {
        // LOG 392: the question's answer is what the agent reads; no reason is asked for.
        await using var world = await WorldAsync(Organisation(Rule("*")), "ticket.question", kind: "question");
        var (status, text) = await ApiWorld.PostAsync(world.As("ann", "approver"), $"runs/{Run}/answers", """{ "wait_id": "w1", "outcome": "teal" }""");
        Assert.True(status == HttpStatusCode.OK, text);
        Assert.Null(((AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!).Reason);
    }

    [Fact]
    public async Task The_reason_is_delivered_with_the_answer_and_recorded_with_it()
    {
        await using var world = await WorldAsync(Organisation(Rule("*")));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("ann", "approver"), "rejected", "requirements omit the audit log")).Status);

        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("rejected", "requirements omit the audit log"), (delivered.Outcome, delivered.Reason));
        Assert.All(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run), a => Assert.Equal("requirements omit the audit log", a.Reason));

        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer,admin"), $"runs/{Run}/abort", """{ "reason": "superseded by FF-2" }""")).Status);
        Assert.Equal("superseded by FF-2", ((AbortArgs)world.Temporal.Updates[^1].Argument!).Reason);
        Assert.Contains(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run), a => a.WaitId == "abort" && a.Reason == "superseded by FF-2");
    }

    [Fact]
    public async Task People_who_answer_the_same_way_in_different_words_count_together()
    {
        await using var world = await WorldAsync(Organisation(Rule("*.spec_approval", minCount: 2)));

        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("ann", "approver"), reason: "covers the audit log")).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("cat", "approver"), reason: "matches the ticket")).Status);

        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("ann, cat", "ann: covers the audit log; cat: matches the ticket"), (delivered.Actor, delivered.Reason));
        Assert.Equal("covers the audit log", (await world.QueryAsync<AnswerRecord>(Queries.Answers, Run))[0].Reason);
    }

    [Fact]
    public async Task Only_the_reasons_given_are_joined_when_several_people_answer()
    {
        await using var world = await WorldAsync(Organisation(Rule("*.spec_approval", minCount: 2)));

        Assert.Equal(HttpStatusCode.Accepted, (await ApiWorld.PostAsync(world.As("ann", "approver"), $"runs/{Run}/answers", """{ "wait_id": "w1", "outcome": "approved" }""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("cat", "approver"), reason: "matches the ticket")).Status);
        Assert.Equal("cat: matches the ticket", ((AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!).Reason);
    }

    [Fact]
    public async Task Min_count_distinct_people_must_answer_the_same_way_before_the_answer_is_delivered()
    {
        await using var world = await WorldAsync(Organisation(Rule("*.spec_approval", minCount: 2)));

        var (first, firstText) = await AnswerAsync(world.As("ann", "approver"));
        Assert.Equal(HttpStatusCode.Accepted, first);
        Assert.Contains("1 of 2 people", firstText, StringComparison.Ordinal);
        // The same person again does not count; someone answering another way does not count either.
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("ann", "approver"))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("bob", "approver"), "rejected")).Status);
        Assert.Empty(world.Temporal.Updates);

        var (second, _) = await AnswerAsync(world.As("cat", "approver"));
        Assert.Equal(HttpStatusCode.OK, second);
        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("approved", "ann, cat"), (delivered.Outcome, delivered.Actor));
        // Each person's answer is recorded as they gave it.
        var answers = await world.QueryAsync<AnswerRecord>(Queries.Answers, Run);
        Assert.Equal(["ann", "ann", "bob", "cat", "cat"], answers.Select(a => a.Actor));
        Assert.Equal(["sent", "recorded"], answers.TakeLast(2).Select(a => a.Result));
    }

    [Fact]
    public async Task A_person_who_changes_their_answer_counts_only_for_their_latest_one()
    {
        await using var world = await WorldAsync(Organisation(Rule("*.spec_approval", minCount: 2)));
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("ann", "approver"))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("ann", "approver"), "rejected", "omits the audit log")).Status);

        // Her withdrawn approval does not make bob's the second.
        var (status, text) = await AnswerAsync(world.As("bob", "approver"));
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Contains("1 of 2 people", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);

        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("cat", "approver"), "rejected", "no tests")).Status);
        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("rejected", "ann, cat", "ann: omits the audit log; cat: no tests"), (delivered.Outcome, delivered.Actor, delivered.Reason));
    }

    [Fact]
    public async Task A_rule_with_min_count_one_delivers_the_first_answer()
    {
        await using var world = await WorldAsync(Organisation(Rule("*")));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("ann", "approver"))).Status);
        Assert.Equal("ann", ((AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!).Actor);
    }

    [Fact]
    public async Task An_answer_through_chat_is_refused_where_the_rule_does_not_allow_chat()
    {
        await using var chatless = await WorldAsync(Organisation(Rule("*")));
        var (status, text) = await AnswerAsync(chatless.As("ann", "approver", channel: "chat"));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("may not be answered from chat", text, StringComparison.Ordinal);
        Assert.Empty(chatless.Temporal.Updates);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(chatless.As("ann", "approver"))).Status);

        await using var chat = await WorldAsync(Organisation(Rule("*", fromChat: true)));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(chat.As("ann", "approver", channel: "chat"))).Status);
    }

    [Fact]
    public async Task A_decision_keeps_its_librarys_view_where_an_organisation_rule_decides_who_answers()
    {
        await using var world = await WorldAsync(Organisation(Rule("*")), "ticket.merge_action");
        await world.LockAsync(Run);

        using var http = world.As("ann", "approver");

        var run = JsonSerializer.Deserialize<RunDetail>(await http.GetStringAsync($"runs/{Run}", TestContext.Current.CancellationToken), ApiJson.Options)!;

        Assert.Equal(Contracts.DecisionView.Merge, Assert.Single(run.Waits).View);
    }

    [Fact]
    public async Task A_rule_on_merge_action_restricts_who_may_answer_the_merge_steps_decision()
    {
        // scm.merge's <level>.merge_action is a decision like any other: its rule, not the catch-all, says who answers (docs/04 section 4.5).
        await using var world = await WorldAsync(Organisation(Rule("*.merge_action", roles: "steerer"), Rule("*")), type: "ticket.merge_action");
        var (refused, text) = await AnswerAsync(world.As("ann", "approver"), "approve");
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Contains("steerer", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);

        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("sam", "steerer"), "approve")).Status);
        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("approve", "sam"), (delivered.Outcome, delivered.Actor));
    }

    [Fact]
    public async Task Merging_anyway_is_for_an_administrator_whom_the_approval_rule_admits_and_not_from_chat()
    {
        await using var world = await WorldAsync(Organisation(Rule("*", fromChat: true)), "ticket.merge_action", "gate", "merge_anyway", "reject");

        var (refused, text) = await AnswerAsync(world.As("ann", "approver,steerer"), "merge_anyway");
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Contains("(merge_anyway): it needs one of the roles admin", text, StringComparison.Ordinal);
        var (chat, chatText) = await AnswerAsync(world.As("ada", "admin", channel: "chat"), "merge_anyway");
        Assert.Equal(HttpStatusCode.Forbidden, chat);
        Assert.Contains("may not be answered from chat", chatText, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);

        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("ada", "admin"), "merge_anyway", "lint is broken")).Status);
        var delivered = (AnswerArgs)Assert.Single(world.Temporal.Updates).Argument!;
        Assert.Equal(("merge_anyway", "ada", "lint is broken"), (delivered.Outcome, delivered.Actor, delivered.Reason));
        Assert.Equal("lint is broken", (await world.QueryAsync<AnswerRecord>(Queries.Answers, Run))[^1].Reason);

        // An organisation that keeps administrators and approvers apart keeps them apart here too.
        var apart = Organisation(Rule("*"));
        await using var separate = await WorldAsync(apart with { Policy = apart.Policy with { AdminIncludesApprover = false } }, "ticket.merge_action");
        Assert.Equal(HttpStatusCode.Forbidden, (await AnswerAsync(separate.As("ada", "admin"), "merge_anyway")).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(separate.As("ada", "admin,approver"), "merge_anyway")).Status);
    }

    [Fact]
    public async Task The_first_matching_rule_wins_over_the_librarys_default_and_the_default_applies_where_none_matches()
    {
        // std declares *.escalation with default_approval steerer, and ticket.spec_approval with approver.
        await using var world = await WorldAsync(Organisation(Rule("ticket.*", roles: "steerer")));
        Assert.Equal(HttpStatusCode.Forbidden, (await AnswerAsync(world.As("ann", "approver"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("sam", "steerer"))).Status);

        await using var library = await WorldAsync(Organisation(Rule("epic.*", roles: "steerer")));
        Assert.Equal(HttpStatusCode.Forbidden, (await AnswerAsync(library.As("sam", "steerer"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(library.As("ann", "approver"))).Status);
    }

    /// <summary>An organisation with no rules whose one library, <c>std</c>, is in a git repository that does not clone.</summary>
    static OrganisationConfig Unreachable => Organisation() with
    {
        Libraries = [new LibrarySourceConfig("std", "git", "", Path.Combine(Path.GetTempPath(), "ff-no-such-" + Guid.NewGuid().ToString("N") + ".git"), "main")],
    };

    [Fact]
    public async Task A_decision_a_library_governs_is_answered_by_the_runs_locked_rules_while_the_librarys_source_is_down()
    {
        // std reserves *.escalation for a steerer; the engine's own default (approver) would let ann in.
        await using var world = await WorldAsync(Unreachable, "epic.escalation");

        var (refused, text) = await AnswerAsync(world.As("ann", "approver"));
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.Contains("steerer", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);

        // Reads judge the wait as the answer does.
        Assert.False(await CanAnswerAsync(world.As("ann", "approver")));
        Assert.True(await CanAnswerAsync(world.As("sam", "steerer")));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("sam", "steerer"))).Status);
    }

    [Fact]
    public async Task A_run_with_no_library_lock_refuses_only_the_answers_a_library_could_govern()
    {
        await using var world = new ApiWorld(Organisation(Rule("ticket.*")));
        await world.RunAsync(Run, "acme/api");
        await world.WaitAsync(Run, "w1", "gate", "epic.escalation");
        await world.WaitAsync(Run, "w2", "gate", "ticket.spec_approval");
        await world.WaitAsync(Run, "w3", "intervention", "epic.escalation");

        var (status, text) = await AnswerAsync(world.As("ann", "approver"));
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("no library lock", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));

        // An organisation rule, and the recover override for an intervention, decide without the libraries.
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("ann", "approver"), $"runs/{Run}/answers", """{ "wait_id": "w2", "outcome": "approved" }""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApiWorld.PostAsync(world.As("sam", "steerer"), $"runs/{Run}/answers", """{ "wait_id": "w3", "action": "retry" }""")).Status);
    }

    /// <summary>
    /// A locked library this API cannot read whole, as after an engine upgrade: its manifest, its decision types file, or one
    /// decision type. The engine's default (approver) would let ann answer what std reserves for a steerer.
    /// </summary>
    [Theory]
    [InlineData("library.yaml", "\n: [")]
    [InlineData("decision_types/standard.yaml", "\n: [")]
    [InlineData("decision_types/standard.yaml", "\n  - description: a type with no name\n")]
    public async Task A_locked_library_whose_decision_types_do_not_all_load_refuses_the_answer(string path, string appended)
    {
        await using var world = new ApiWorld(Organisation());
        await world.RunAsync(Run, "acme/api");
        await world.LockAsync(Run, path, appended);
        await world.WaitAsync(Run, "w1", "gate", "epic.escalation");

        // Twice: the libraries are read, then come from the cache.
        foreach (var person in new[] { world.As("ann", "approver"), world.As("sam", "steerer") })
        {
            Assert.False(await CanAnswerAsync(person));
            var (status, text) = await AnswerAsync(person);
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Contains("who may answer epic.escalation", text, StringComparison.Ordinal);
        }

        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
    }

    [Fact]
    public async Task A_locked_library_with_an_unreadable_file_that_holds_no_decision_types_still_judges_the_answer()
    {
        await using var world = new ApiWorld(Organisation());
        await world.RunAsync(Run, "acme/api");
        await world.LockAsync(Run, "status_map.yaml", "\n: [");
        await world.WaitAsync(Run, "w1", "gate", "epic.escalation");

        Assert.Equal(HttpStatusCode.Forbidden, (await AnswerAsync(world.As("ann", "approver"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(world.As("sam", "steerer"))).Status);
    }

    static async Task<bool> CanAnswerAsync(HttpClient http) =>
        Assert.Single(JsonSerializer.Deserialize<RunDetail>(await http.GetStringAsync($"runs/{Run}", TestContext.Current.CancellationToken), ApiJson.Options)!.Waits).CanAnswer;

    [Fact]
    public async Task A_teams_rule_comes_before_the_organisations_for_its_runs()
    {
        var organisation = Organisation(Rule("*")) with
        {
            Teams = new Dictionary<string, TeamConfig> { ["api"] = new("api", ["acme/api"], [Rule("ticket.*", minCount: 2)], new Dictionary<string, PeopleRoleConfig>()) },
        };
        await using var world = await WorldAsync(organisation);
        Assert.Equal(HttpStatusCode.Accepted, (await AnswerAsync(world.As("ann", "approver"))).Status);
    }

    [Fact]
    public async Task No_authenticated_caller_may_act_as_policy()
    {
        await using var world = await WorldAsync(Organisation(Rule("*")));
        var (status, text) = await AnswerAsync(world.As("policy", "approver,steerer,admin"));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("actor of automatic answers", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await ApiWorld.PostAsync(world.As("policy", "admin"), $"runs/{Run}/overrides",
            """{ "key": "skip", "reason": "r" }""")).Status);
        Assert.Empty(world.Temporal.Updates);
    }

    /// <summary>
    /// A reason is at most 4 KB of UTF-8 (LOG 432), counted in bytes: 2,049 two-byte characters are refused on every route
    /// that takes one, a question's answer included, and nothing is recorded or delivered; 4,096 one-byte characters are taken.
    /// </summary>
    [Fact]
    public async Task A_reason_over_four_kilobytes_is_refused_on_every_route_that_takes_one()
    {
        await using var world = await WorldAsync(Organisation(Rule("*")));
        await world.WaitAsync(Run, "w2", "question", "ticket.question");
        var admin = world.As("ann", "approver,steerer,admin");
        var tooLong = new string('é', 2049);

        var refusals = new[]
        {
            await ApiWorld.PostAsync(admin, $"runs/{Run}/answers", $$"""{ "wait_id": "w1", "outcome": "approved", "reason": "{{tooLong}}" }"""),
            await ApiWorld.PostAsync(admin, $"runs/{Run}/answers", $$"""{ "wait_id": "w2", "outcome": "teal", "reason": "{{tooLong}}" }"""),
            await ApiWorld.PostAsync(admin, $"runs/{Run}/abort", $$"""{ "reason": "{{tooLong}}" }"""),
            await ApiWorld.PostAsync(admin, $"runs/{Run}/overrides", $$"""{ "key": "skip", "step_id": "implement", "reason": "{{tooLong}}" }"""),
        };

        Assert.All(refusals, r => Assert.Equal((HttpStatusCode.BadRequest, true), (r.Status, r.Body.Contains("at most 4096 bytes", StringComparison.Ordinal))));
        Assert.Empty(world.Temporal.Updates);
        Assert.Empty(await world.QueryAsync<AnswerRecord>(Queries.Answers, Run));
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(admin, reason: new string('a', ApiApp.MaxReasonBytes))).Status);
    }
}
