using System.Text;
using System.Text.RegularExpressions;
using FeatureFlow.Interpreter;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace FeatureFlow.Console.Tests;

/// <summary>
/// The decision popups (design-v2 s4.5; plan package e): each kind opened from its wait's route, read from what the API
/// gives it, and answered as the run takes it (POST /runs/{id}/answers, or a session's submit), the popup closing once taken.
/// </summary>
public sealed class DecisionTests(BrowserFixture browser) : BrowserTest(browser)
{
    /// <summary>The open decision popup.</summary>
    ILocator Dialog => Page.GetByRole(AriaRole.Dialog);

    ILocator Answer(string name) => Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" }).GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    ILocator Button(string name) => Dialog.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    /// <summary>Opens the console at the wait's route, which opens its popup.</summary>
    async Task OpenAsync(DecisionScenario s, ScenarioWait wait)
    {
        await OpenAsync($"#/runs/{s.Tree.Root}/waits/{wait.RunId}/{wait.WaitId}");
        await Expect(Dialog.Locator(".ff-dec")).ToBeVisibleAsync();
    }

    async Task<string> TextAsync(string reference)
    {
        await using var stream = (await Engine.Artifacts.GetAsync(new ArtifactRef(reference), Ct)).Unwrap();
        return await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync(Ct);
    }

    async Task ClosedAsync() => await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });

    [Fact]
    public async Task A_spec_approval_shows_what_changed_the_requirements_with_their_cover_and_rejecting_needs_a_reason()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Spec);

        await Expect(Dialog.GetByRole(AriaRole.List, new() { Name = "What changed" }).GetByRole(AriaRole.Listitem))
            .ToHaveTextAsync(["R2 split into R2 and R3", "AC-002 verified by a unit test"]);
        var requirements = Dialog.GetByRole(AriaRole.Table, new() { Name = "Requirements" });
        await Expect(requirements.Locator("tbody tr")).ToHaveCountAsync(2);
        await Expect(requirements.Locator("tbody tr").Nth(0)).ToContainTextAsync("✓ AC-001");
        await Expect(requirements.Locator("tbody tr").Nth(1)).ToContainTextAsync("not covered");
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "Acceptance criteria" })).ToContainTextAsync("unit tier test in acme/api");
        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" })).ToContainTextAsync("2 requirements · 1 acceptance criterion · 1 not covered");

        await Answer("Reject…").ClickAsync();
        await Expect(Dialog.Locator(".ff-dec-param")).ToContainTextAsync("work branch is reset to where planning started");
        var reject = Button("Reject");
        await Expect(reject).ToBeDisabledAsync();
        await Dialog.GetByLabel("Reason (required)").FillAsync("R-002 has no criterion");
        await reject.ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal((s.Spec.WaitId, "rejected", "R-002 has no criterion"), (answer.WaitId, answer.Outcome, answer.Reason));
    }

    [Fact]
    public async Task A_consumed_artifacts_pop_out_icon_opens_it_full_size_from_needs_me_and_from_the_workspace()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync("#/needs");
        await Page.Locator($"article.ff-item[data-run='{s.Spec.RunId}'][data-wait='{s.Spec.WaitId}']").GetByRole(AriaRole.Button, new() { Name = "Review and answer" }).ClickAsync();
        var consumed = Page.GetByRole(AriaRole.List, new() { Name = "Consumed" });
        await consumed.GetByRole(AriaRole.Button, new() { Name = "Open requirements full size" }).ClickAsync();
        await Expect(Popup("requirements").Locator(".ff-viewer-name")).ToHaveTextAsync("requirements");
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Popup("requirements")).ToHaveCountAsync(0);

        // In the workspace too, over the decision.
        await GoAsync($"#/runs/{s.Tree.Root}/waits/{s.Spec.RunId}/{s.Spec.WaitId}");
        await consumed.GetByRole(AriaRole.Button, new() { Name = "Open delivery_plan full size" }).ClickAsync();
        await Expect(Popup("delivery_plan").Locator(".ff-viewer-name")).ToHaveTextAsync("delivery_plan");
        await Expect(Page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(2);
    }

    [Fact]
    public async Task A_triage_shows_the_findings_needing_the_person_and_sends_what_it_shows()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Triage);

        // Only the finding that needs the person is a card; the one a person decided and the rest are folded, read only.
        await Expect(Dialog.GetByRole(AriaRole.Article)).ToHaveCountAsync(1);
        var card = Dialog.GetByRole(AriaRole.Article, new() { Name = "Finding " + s.Needing });
        await Expect(card).ToContainTextAsync("Compilation error in initial commit");
        await Expect(card.GetByRole(AriaRole.List, new() { Name = "History of " + s.Needing })).ToContainTextAsync("declined");
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "Decided by a person", IncludeHidden = true })).ToContainTextAsync(s.DecidedByPerson);
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "The rest of the ledger", IncludeHidden = true })).ToContainTextAsync(s.Ledger);

        var send = Answer("Send triage");
        await Expect(Dialog.GetByLabel("Tally")).ToContainTextAsync("0 of 1 decided");
        // On the answer row, right-aligned (mock-up 03).
        var answers = Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" });
        Assert.Equal(await answers.EvaluateAsync<double>("e => e.getBoundingClientRect().right"),
            await Dialog.GetByLabel("Tally").EvaluateAsync<double>("e => e.getBoundingClientRect().right"), 2);
        await card.GetByRole(AriaRole.Radio, new() { Name = "Decline" }).ClickAsync();
        // A state without its reason is not a decision yet: said, not blocked.
        var undecided = Dialog.GetByText("1 finding has no state or no reason and is left out");
        await Expect(undecided).ToBeVisibleAsync();
        await card.GetByLabel("Reason for " + s.Needing).FillAsync("HEAD is correct: \"a process note\"");
        await Expect(Dialog.GetByLabel("Tally")).ToContainTextAsync("1 of 1 decided");
        await Expect(undecided).ToHaveCountAsync(0);

        const string expected = "schema: 1\nentries:\n  - finding: F-E9EA33EE28\n    state: declined\n    reason: \"HEAD is correct: \\\"a process note\\\"\"\n";
        Assert.Equal(expected, await Dialog.GetByLabel("What will be sent", new() { }).TextContentAsync());
        await send.ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal("triaged", answer.Outcome);
        Assert.Equal(expected, await TextAsync(answer.Artifacts!["person_triage"]));
    }

    [Fact]
    public async Task A_triage_with_a_finding_undecided_is_warned_about_and_sent()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Triage);

        await Expect(Dialog.GetByText("1 finding has no state or no reason and is left out")).ToBeVisibleAsync();
        await Answer("Send triage").ClickAsync();

        // The API's own check of the triage's type takes it: its entries are an empty list.
        await ClosedAsync();
        Assert.Equal("schema: 1\nentries: []\n  # F-E9EA33EE28: not decided yet\n", await TextAsync(Assert.Single(Engine.Answers).Artifacts!["person_triage"]));
    }

    [Fact]
    public async Task Marking_a_finding_fixed_with_nothing_known_to_be_committed_is_warned_about_and_sent()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Triage);

        var card = Dialog.GetByRole(AriaRole.Article, new() { Name = "Finding " + s.Needing });
        await Expect(card).ToContainTextAsync("Mark fixed may be refused: nothing has been committed since it was raised, as far as the run recorded.");
        await card.GetByRole(AriaRole.Radio, new() { Name = "Mark fixed" }).ClickAsync();
        await card.GetByLabel("Reason for " + s.Needing).FillAsync("fixed in 20f1d7e");
        await Answer("Send triage").ClickAsync();

        await ClosedAsync();
        Assert.Contains("state: fixed", await TextAsync(Assert.Single(Engine.Answers).Artifacts!["person_triage"]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Escalating_instead_of_triaging_needs_no_reason()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Triage);

        await Answer("Escalate instead…").ClickAsync();
        await Expect(Dialog.GetByLabel("Reason (optional)")).ToBeVisibleAsync();
        await Button("Escalate").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal(("escalate", null), (answer.Outcome, answer.Reason));
    }

    [Fact]
    public async Task Rejecting_a_patch_needs_no_reason()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Patch);

        await Answer("Reject…").ClickAsync();
        await Expect(Dialog.GetByLabel("Reason (optional)")).ToBeVisibleAsync();
        await Button("Reject").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal(("reject", null), (answer.Action, answer.Reason));
    }

    [Fact]
    public async Task A_triage_is_sent_with_the_outcome_that_produces_the_persons_triage_whatever_the_choices_order()
    {
        var s = await Engine.DecisionsAsync();
        // The same wait, its choices led by an outcome that does not produce person_triage.
        await Engine.OpenWaitAsync(s.Tree.Triage.RunId, "gate", s.Tree.Triage.StepId, "findings.triage", "Triage the findings the agent may not clear",
            ["held", "triaged", "escalate"], s.Tree.Triage.WaitId);
        await OpenAsync(s, s.Tree.Triage);

        var card = Dialog.GetByRole(AriaRole.Article, new() { Name = "Finding " + s.Needing });
        await card.GetByRole(AriaRole.Radio, new() { Name = "Decline" }).ClickAsync();
        await card.GetByLabel("Reason for " + s.Needing).FillAsync("not a defect");
        await Answer("Send triage").ClickAsync();

        await ClosedAsync();
        Assert.Equal("triaged", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task A_triage_the_api_refuses_shows_its_errors_in_place_and_the_popup_stays()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Triage);
        // A triage the form cannot build: the request is altered on its way, so the API's own check (A10) refuses it.
        await Page.RouteAsync("**/runs/*/answers", async route =>
        {
            var body = route.Request.PostData!.Replace("state: declined", "state: closed", StringComparison.Ordinal);
            await route.ContinueAsync(new() { PostData = Encoding.UTF8.GetBytes(body) });
        });

        var card = Dialog.GetByRole(AriaRole.Article, new() { Name = "Finding " + s.Needing });
        await card.GetByRole(AriaRole.Radio, new() { Name = "Decline" }).ClickAsync();
        await card.GetByLabel("Reason for " + s.Needing).FillAsync("HEAD is correct");
        await Answer("Send triage").ClickAsync();

        var refused = Dialog.GetByRole(AriaRole.Alert, new() { Name = "Refused" });
        await Expect(refused.GetByRole(AriaRole.Listitem).First).ToContainTextAsync("person_triage");
        await Expect(refused.GetByRole(AriaRole.Listitem).First).ToContainTextAsync("state");
        await Expect(Dialog).ToBeVisibleAsync();
        Assert.Empty(Engine.Answers);
    }

    /// <summary>Opens a run's wait at its own route.</summary>
    async Task OpenAsync(ScenarioWait wait)
    {
        await OpenAsync($"#/runs/{wait.RunId}/waits/{wait.RunId}/{wait.WaitId}");
        await Expect(Dialog.Locator(".ff-dec")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task An_organisations_own_decision_type_on_the_triage_view_sends_its_own_artifact_and_offers_its_other_outcomes()
    {
        var wait = await Engine.OwnDecisionAsync("sort", "acme.sort_findings", ["sorted", "set_aside"]);
        await Engine.FindingAsync(wait.RunId, "F-1", "missing_test", "No test", "high", true, ("triaged", "escalated", "triager", "Needs a person"));
        await OpenAsync(wait);

        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" }).GetByRole(AriaRole.Button))
            .ToHaveTextAsync(["Send triage", "Set aside instead…", "next undecided ↓"]);
        var card = Dialog.GetByRole(AriaRole.Article, new() { Name = "Finding F-1" });
        await card.GetByRole(AriaRole.Radio, new() { Name = "Decline" }).ClickAsync();
        await card.GetByLabel("Reason for F-1").FillAsync("not a defect");
        await Answer("Send triage").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal("sorted", answer.Outcome);
        Assert.Contains("finding: F-1", await TextAsync(answer.Artifacts!["sorted_findings"]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_organisations_own_decision_type_can_use_the_spec_view()
    {
        await OpenAsync(await Engine.OwnDecisionAsync("scope", "acme.scope_check", ["approved", "too_big"]));

        await Expect(Dialog.GetByRole(AriaRole.Heading, new() { Name = "Acceptance criteria and how each is verified" })).ToBeVisibleAsync();
        await Answer("too_big…").ClickAsync();
        await Expect(Dialog.Locator(".ff-dec-param")).ToContainTextAsync("The plan goes back to sort");
        await Dialog.GetByLabel("Reason (required)").FillAsync("split it");
        await Button("too_big").ClickAsync();

        await ClosedAsync();
        Assert.Equal("too_big", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task An_organisations_own_decision_type_can_use_the_merge_view_which_does_not_say_the_engine_merges()
    {
        await OpenAsync(await Engine.OwnDecisionAsync("ship", "acme.ship", ["shipped", "held"]));

        await Expect(Dialog.GetByLabel("Ticks")).ToBeVisibleAsync();
        await Expect(Dialog).Not.ToContainTextAsync("makes the engine merge");
        await Answer("held…").ClickAsync();
        await Expect(Dialog.Locator(".ff-dec-param")).ToContainTextAsync("The run goes on to scope.");
        await Answer("shipped").ClickAsync();

        await ClosedAsync();
        Assert.Equal("shipped", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task A_general_decision_asks_for_the_artifact_an_outcome_produces_and_only_a_reason_where_it_produces_none()
    {
        await OpenAsync(await Engine.OwnDecisionAsync("note", "acme.release_note", ["written", "refused"]));

        // The step produces its note on success only: refusing asks for no text.
        await Answer("refused…").ClickAsync();
        await Expect(Dialog.GetByLabel("release_note")).ToHaveCountAsync(0);
        await Answer("written…").ClickAsync();
        await Expect(Button("written")).ToBeDisabledAsync();
        await Dialog.GetByLabel("release_note").FillAsync("Widgets can be listed.");
        await Button("written").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal("written", answer.Outcome);
        Assert.Equal("Widgets can be listed.", await TextAsync(answer.Artifacts!["release_note"]));
    }

    [Fact]
    public async Task A_triage_of_a_run_locked_before_views_is_answered_on_the_general_screen()
    {
        var s = await Engine.DecisionsAsync();
        await Engine.LockWithoutViewsAsync(s.Tree.Triage.RunId);
        await OpenAsync(s, s.Tree.Triage);

        await Expect(Dialog.GetByRole(AriaRole.Heading, new() { Name = "What each answer does" })).ToBeVisibleAsync();
        await Answer("triaged…").ClickAsync();
        await Dialog.GetByLabel("person_triage").FillAsync($"schema: 1\nentries:\n  - {{ finding: {s.Needing}, state: declined, reason: not a defect }}\n");
        await Button("triaged").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal("triaged", answer.Outcome);
        Assert.Contains(s.Needing, await TextAsync(answer.Artifacts!["person_triage"]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_merge_of_a_run_locked_before_views_is_answered_on_the_general_screen()
    {
        var s = await Engine.DecisionsAsync();
        await Engine.LockWithoutViewsAsync(s.Tree.Merge.RunId);
        await OpenAsync(s, s.Tree.Merge);

        await Expect(Dialog.GetByRole(AriaRole.Heading, new() { Name = "What each answer does" })).ToBeVisibleAsync();
        await Answer("approve").ClickAsync();

        await ClosedAsync();
        Assert.Equal("approve", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task A_merge_shows_its_pull_request_with_files_and_checks_and_approve_merges()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Merge);

        await Expect(Dialog.Locator(".ff-dec-facts4")).ToContainTextAsync("#201 ↗");
        await Expect(Dialog.Locator(".ff-dec-facts4")).ToContainTextAsync("+12 −3 in 1 file");
        await Expect(Dialog.Locator(".ff-dec-facts4")).Not.ToContainTextAsync("1 files");
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "Files" })).ToContainTextAsync("src/Widgets.cs");
        var log = Dialog.GetByRole(AriaRole.Table, new() { Name = "Checks" }).GetByRole(AriaRole.Link, new() { Name = "log ↗" });
        await Expect(log).ToHaveAttributeAsync("href", "https://github.com/acme/api/actions/runs/1");
        await Expect(Dialog.GetByRole(AriaRole.Link, new() { Name = "Open pull request ↗" })).ToHaveAttributeAsync("href", "https://github.com/acme/api/pull/201");
        await Expect(Button("Open review report ⧉")).ToBeEnabledAsync();
        // The report opens in the tree the popup was opened in, its run selected, not with the child run as a tree.
        var opened = Page.Context.WaitForPageAsync();
        await Button("Open review report ⧉").ClickAsync();
        var report = await opened;
        Assert.NotEqual(s.Tree.Root, s.Tree.Merge.RunId);
        Assert.EndsWith($"#/runs/{s.Tree.Root}/review/{s.Tree.Merge.RunId}", report.Url);
        await report.CloseAsync();
        await Expect(Dialog.GetByLabel("Ticks")).ToContainTextAsync("✓ CI passed");
        await Expect(Dialog).ToContainTextAsync("Approve makes the engine merge the commit named below, and no other");
        // A refusal is shown with the code host's reason, without opening anything.
        await Expect(Dialog.GetByText("the code host refused the engine's merge (rejected: Changes must be made through a pull request.)")).ToBeVisibleAsync();
        await Expect(Dialog).ToContainTextAsync("No trace in this run");
        await Expect(Dialog).ToContainTextAsync("No criteria recorded.");
        // The links sit on the answer row, beside Approve and Reject (mock-up 04).
        var row = Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" });
        await Expect(row.GetByRole(AriaRole.Link, new() { Name = "Open pull request ↗" })).ToBeVisibleAsync();
        Assert.Equal(await Answer("Approve merge").EvaluateAsync<double>("b => b.getBoundingClientRect().top"),
            await row.GetByRole(AriaRole.Link, new() { Name = "Open pull request ↗" }).EvaluateAsync<double>("a => a.getBoundingClientRect().top"), 6);

        await Answer("Approve merge").ClickAsync();
        await ClosedAsync();
        Assert.Equal("approve", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task A_merge_without_evidence_lists_what_is_missing_and_merging_anyway_needs_a_reason()
    {
        var s = await Engine.DecisionsAsync();
        var run = s.Tree.Merge.RunId;
        await Engine.CloseWaitAsync(run, s.Tree.Merge.WaitId);
        var wait = await Engine.OpenWaitAsync(run, "gate", "deliver.merge", "ticket.merge_action",
            "may acme/api#201 be merged? Missing: require_checks: no passing ci.checks result", ActionDecisions.WithoutEvidence);
        await OpenAsync(s, s.Tree.Merge with { WaitId = wait });

        await Expect(Dialog.GetByText("Missing: require_checks: no passing ci.checks result")).ToBeVisibleAsync();
        await Expect(Dialog).ToContainTextAsync("This commit lacks evidence the merge needs");
        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" }).GetByRole(AriaRole.Button))
            .ToHaveTextAsync(["Check again", "Merge anyway…", "Reject…", "Open review report ⧉"]);
        await Answer("Merge anyway…").ClickAsync();
        await Expect(Button("Merge anyway")).ToBeDisabledAsync();
        await Dialog.GetByLabel("Reason (required)").FillAsync("lint is broken");
        await Button("Merge anyway").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal(("merge_anyway", "lint is broken"), (answer.Outcome, answer.Reason));
    }

    [Fact]
    public async Task An_intervention_says_why_it_stopped_and_grants_attempts()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Intervention);

        await Expect(Dialog.GetByLabel("Why it stopped")).ToContainTextAsync("3 of 3 attempts used");
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "Sent back" }).Locator("tbody tr")).ToHaveCountAsync(3);
        await Expect(Dialog.GetByLabel("Why it stopped")).ToContainTextAsync("likely to repeat");
        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" }).GetByRole(AriaRole.Button))
            .ToHaveTextAsync(["Retry", "Grant attempts…", "Go to a step…", "Re-plan…", "End the run…"]);

        await Answer("Go to a step…").ClickAsync();
        await Expect(Dialog.GetByLabel("Step").Locator("optgroup").First).ToBeAttachedAsync();
        await Answer("Grant attempts…").ClickAsync();
        await Dialog.GetByLabel("Grant").FillAsync("2");
        await Dialog.GetByLabel("Comment").FillAsync("one more go");
        await Button("Grant and retry").ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal(("grant_attempts", 2L, "one more go"), (answer.Action, answer.Attempts, answer.Reason));
    }

    [Fact]
    public async Task Going_past_a_protected_step_from_an_intervention_is_confirmed_with_a_comment()
    {
        var s = await Engine.DecisionsAsync();
        Engine.LeavesUnrun["verify.tests"] = ["approve_spec"];
        await OpenAsync(s, s.Tree.Intervention);

        await Answer("Go to a step…").ClickAsync();
        await Dialog.GetByLabel("Step").SelectOptionAsync("verify.tests");
        await Button("Go to step").ClickAsync();
        await Expect(Dialog.GetByRole(AriaRole.List, new() { Name = "Protected steps left unrun" })).ToContainTextAsync("approve_spec", new() { Timeout = 5_000 });
        await Expect(Button("Confirm")).ToBeDisabledAsync();
        await Dialog.GetByLabel("Comment").FillAsync("tested by hand");
        await Button("Confirm").ClickAsync();

        await ClosedAsync();
        var answer = Engine.Answers[^1];
        Assert.Equal(("go_to", "verify.tests", "tested by hand"), (answer.Action, answer.StepId, answer.Reason));
        Assert.Equal(["approve_spec"], answer.Skips!);
    }

    [Fact]
    public async Task A_patch_approval_shows_the_plan_as_it_would_become_with_its_changes_marked()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Patch);

        await Expect(Dialog).ToContainTextAsync("INV-2 needs a migration first");
        var plan = Dialog.GetByRole(AriaRole.Table, new() { Name = "Proposed plan" });
        await Expect(plan.Locator("tr[data-change='added']")).ToContainTextAsync("migrate");
        await Expect(plan.Locator("tr[data-change='added']")).ToContainTextAsync("+ added");
        await Expect(plan.Locator("tr[data-change='changed']", new() { HasText = "tickets.plan" })).ToContainTextAsync("~ changed");

        await Answer("Approve").ClickAsync();
        await ClosedAsync();
        Assert.Equal("approve", Assert.Single(Engine.Answers).Action);
    }

    [Fact]
    public async Task A_question_is_answered_with_an_offered_option_or_written_text()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Question);

        await Expect(Dialog).ToContainTextAsync("Are XLSX exports in scope, or CSV only?");
        await Expect(Button("Send")).ToBeDisabledAsync();
        await Dialog.GetByLabel("Answer", new() { Exact = true }).FillAsync("CSV only, for now");
        await Button("Send").ClickAsync();

        await ClosedAsync();
        Assert.Equal("CSV only, for now", Assert.Single(Engine.Answers).Outcome);
    }

    [Fact]
    public async Task Clear_and_continue_at_a_breakpoint_clears_it_then_continues()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Breakpoint);

        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" }).GetByRole(AriaRole.Button).First).ToHaveTextAsync("Continue");
        await Dialog.GetByLabel("Comment").FillAsync("seen enough");
        await Answer("Clear and continue").ClickAsync();

        await ClosedAsync();
        var o = Assert.Single(Engine.Overrides);
        Assert.Equal(("breakpoint", "verify.tests", "false", "seen enough"), (o.Key, o.StepId, o.Change["set"], o.Reason));
        Assert.Equal("continue", Assert.Single(Engine.Answers).Action);
    }

    [Fact]
    public async Task A_session_card_gives_the_command_its_drafts_and_submits_a_commit()
    {
        var s = await Engine.DecisionsAsync();
        // Two checks run on the session's branch: Submit is prefilled from the newer's commit (plan risk 11).
        var sid = $"{s.Tree.Root}-session-1";
        await Engine.AppendAsync(new FeatureFlow.Providers.Abstractions.RecordBatch(SessionChecks:
        [
            new(sid, "check-1", "check_requirements", new string('b', 40), "{}", "passed", null, DateTimeOffset.UtcNow.AddMinutes(-10)),
            new(sid, "check-2", "check_requirements", new string('c', 40), "{}", "passed", null, DateTimeOffset.UtcNow.AddMinutes(-2)),
        ]));
        await OpenAsync(s, s.Tree.Session);

        await Expect(Dialog.GetByLabel("Open command")).ToHaveTextAsync(new Regex("^ff session fetch .+ --out \\.ff-session$"));
        await Expect(Dialog).ToContainTextAsync("ff/session/");
        await Expect(Dialog.Locator("summary", new() { HasText = "requirements.yaml" })).ToBeVisibleAsync();
        await Expect(Dialog.GetByLabel("Check", new() { Exact = true })).ToHaveValueAsync("check_requirements");
        await Expect(Dialog.GetByRole(AriaRole.Table, new() { Name = "Checks" }).Locator("tr")).ToHaveCountAsync(2);

        await Answer("Submit…").ClickAsync();
        var submit = Button("Submit");
        await Expect(Dialog.GetByLabel("Commit to submit")).ToHaveValueAsync(new string('c', 40));
        await Dialog.GetByLabel("Commit to submit").FillAsync("not a commit");
        await Expect(submit).ToBeDisabledAsync();
        // Upper case too, as the API takes it.
        await Dialog.GetByLabel("Commit to submit").FillAsync(new string('A', 40));
        await submit.ClickAsync();

        await ClosedAsync();
        var answer = Assert.Single(Engine.Answers);
        Assert.Equal(("submitted", new string('A', 40)), (answer.Outcome, answer.Revision));
    }

    [Fact]
    public async Task A_min_count_decision_shows_its_progress_and_an_answer_that_waits_for_more_people_is_recorded()
    {
        UseWorld("none", [new FeatureFlow.Model.ApprovalRule("m7s.*", [FeatureFlow.Model.PeopleRoles.Approver], 2, false, new FeatureFlow.Model.Cap<bool>(false, false))]);
        var runId = await World.StartRunAsync();
        var route = $"#/runs/{runId}/waits/{runId}/gate-1";
        await OpenAsync(route);
        await Expect(Dialog).ToContainTextAsync("0 of 2 people");

        await Answer("approved").ClickAsync();
        await ClosedAsync();
        Assert.Empty(Engine.Answers);

        await GoAsync("#/runs");
        await GoAsync(route);
        await Expect(Dialog).ToContainTextAsync("approved: 1 of 2 people (local)", new() { Timeout = 5_000 });
    }

    [Fact]
    public async Task A_caller_who_may_not_answer_is_told_so_and_offered_no_answer()
    {
        // No one answers a wait of a run that is no longer running.
        await Engine.RunAsync("run-done", status: "completed");
        await Engine.OpenWaitAsync("run-done");
        await OpenAsync("#/runs/run-done/waits/run-done/gate-1");

        await Expect(Dialog).ToContainTextAsync("You may not answer this.");
        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" })).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_decision_that_has_closed_says_so_and_offers_no_answer()
    {
        var s = await Engine.DecisionsAsync();
        await OpenAsync(s, s.Tree.Question);
        await Expect(Answer("Write an answer")).ToBeVisibleAsync();

        await Engine.CloseWaitAsync(s.Tree.Question.RunId, s.Tree.Question.WaitId);

        await Expect(Dialog).ToContainTextAsync("This decision is closed.", new() { Timeout = 5_000 });
        await Expect(Dialog.GetByRole(AriaRole.Group, new() { Name = "Answers" })).ToHaveCountAsync(0);
    }
}
