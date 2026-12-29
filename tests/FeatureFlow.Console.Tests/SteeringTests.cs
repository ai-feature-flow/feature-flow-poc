using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace FeatureFlow.Console.Tests;

/// <summary>
/// A step's Steer ▾ and Edit step (design-v2 s4.4; plan package e), in the step's detail: each opens a form that previews
/// its consequence, needs a reason only where the API does, and is applied with POST /runs/{id}/overrides; what the engine
/// says one would cancel or leave unrun is listed and confirmed first; Edit step adds instructions to the next prompt (s1.3); what the core would refuse on
/// the step now is disabled with why.
/// </summary>
public sealed class SteeringTests(BrowserFixture browser) : BrowserTest(browser)
{
    ILocator Dialog => Page.GetByRole(AriaRole.Dialog);

    ILocator Steer => Page.GetByRole(AriaRole.Button, new() { Name = "Steer ▾", Exact = true });

    ILocator Item(string name) => Page.GetByRole(AriaRole.Menu, new() { Name = "Steer" }).GetByRole(AriaRole.Menuitem, new() { Name = name });

    ILocator Apply => Dialog.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true });

    /// <summary>The scenario, open at a step of one of its runs.</summary>
    async Task<ProjectScenario> OpenStepAsync(Func<ProjectScenario, string> run, string stepId)
    {
        var s = await Engine.ProjectTreeAsync();
        await OpenAsync($"#/runs/{s.Root}/steps/{run(s)}/{stepId}");
        await Expect(Steer).ToBeVisibleAsync();
        return s;
    }

    [Fact]
    public async Task Pause_before_previews_its_consequence_and_its_reason_is_optional()
    {
        await OpenStepAsync(s => s.Tickets[0], "implement");

        await Steer.ClickAsync();
        await Item("Pause before").ClickAsync();
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("The run pauses before implement starts");
        await Expect(Dialog.GetByLabel("Reason (optional)")).ToHaveValueAsync("");
        await Apply.ClickAsync();

        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });
        var o = Assert.Single(Engine.Overrides);
        Assert.Equal(("breakpoint", "implement", null, "true"), (o.Key, o.StepId, o.Reason, o.Change["set"]));
    }

    [Fact]
    public async Task Go_to_a_step_lists_what_the_engine_cancels_and_leaves_unrun_and_does_it_once_confirmed()
    {
        await OpenStepAsync(s => s.Tickets[3], "implement");
        Engine.LeavesUnrun["plan.plan"] = ["verify.tests"];

        await Steer.ClickAsync();
        await Item("Go to a step…").ClickAsync();
        var target = Dialog.GetByLabel("Continue from");
        await Expect(target).ToHaveValueAsync("implement");
        var consequence = Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" });
        await Expect(consequence).ToContainTextAsync("The run continues at implement");
        await Expect(consequence).ToContainTextAsync("Your reason is given to it as why it runs.");
        await target.SelectOptionAsync("plan.plan");
        await Dialog.GetByLabel("Clean up: reset the branch first").CheckAsync();
        await Expect(consequence).ToContainTextAsync("The run continues at plan.plan, after the branch is reset to where that step started");
        await Expect(Apply).ToBeDisabledAsync();
        await Dialog.GetByLabel("Reason (required)").FillAsync("the plan missed the export");
        await Apply.ClickAsync();

        // Ticket 4's implementer runs with a question open, and a triage waits on a person. Nothing is done yet.
        var asked = Dialog.GetByRole(AriaRole.Note, new() { Name = "To confirm" });
        var cancelled = asked.GetByRole(AriaRole.List, new() { Name = "Cancelled" });
        await Expect(cancelled).ToContainTextAsync("implement (waiting: question)", new() { Timeout = 5_000 });
        await Expect(cancelled).ToContainTextAsync("verify.fix.person_triage (waiting: gate)");
        await Expect(asked.GetByRole(AriaRole.List, new() { Name = "Protected steps left unrun" })).ToContainTextAsync("verify.tests");
        // Another target is another question.
        await target.SelectOptionAsync("implement");
        await Expect(asked).ToHaveCountAsync(0);
        await target.SelectOptionAsync("plan.plan");
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true }).ClickAsync();

        // The engine's reply names what it did; the popup stays until closed.
        await Expect(Dialog.GetByRole(AriaRole.Status)).ToContainTextAsync("applied: continues at plan.plan; skipped verify.tests; cancelled", new() { Timeout = 5_000 });
        var o = Engine.Overrides[^1];
        Assert.Equal(("go_to", "plan.plan", "the plan missed the export", "true"), (o.Key, o.StepId, o.Reason, o.Change["clean_up"]));
        Assert.Equal("verify.tests", o.Change["skips"]);
        Assert.Equal(["implement", "verify.fix.person_triage"], o.Change["cancels"].Split(',').Order());
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Done", Exact = true }).ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_running_step_is_skipped_once_its_cancelling_is_confirmed_and_a_run_that_moved_on_asks_again()
    {
        var s = await Engine.ProjectTreeAsync();
        await Engine.TraceAsync(s.Tickets[0], "started", "implement", "execution 1");
        await OpenAsync($"#/runs/{s.Root}/steps/{s.Tickets[0]}/implement");
        // Else the page goes to verify.tests once it starts below, and Steer is that step's.
        await Page.GetByRole(AriaRole.Button, new() { Name = "Follow current" }).ClickAsync();

        await Steer.ClickAsync();
        await Item("Go to a step…").ClickAsync();
        await Dialog.GetByLabel("Reason (required)").FillAsync("start again");
        await Apply.ClickAsync();
        var confirm = Dialog.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true });
        await Expect(confirm).ToBeVisibleAsync(new() { Timeout = 5_000 });
        await Engine.TraceAsync(s.Tickets[0], "started", "verify.tests", "execution 1");
        await confirm.ClickAsync();
        await Expect(Dialog).ToContainTextAsync("The run has moved on since you were asked", new() { Timeout = 5_000 });
        await Expect(Dialog.GetByRole(AriaRole.List, new() { Name = "Cancelled" })).ToContainTextAsync("verify.tests");
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();

        await Steer.ClickAsync();
        await Item("Skip").ClickAsync();
        await Dialog.GetByLabel("Outcome").SelectOptionAsync("implemented");
        await Apply.ClickAsync();
        // Cancelling work needs a reason, so Confirm waits for one.
        await Expect(confirm).ToBeDisabledAsync(new() { Timeout = 5_000 });
        await Dialog.GetByLabel("Reason (required)").FillAsync("done by hand");
        await confirm.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });
        var o = Engine.Overrides[^1];
        Assert.Equal(("skip", "implement", "done by hand", "implement"), (o.Key, o.StepId, o.Reason, o.Change["cancels"]));
    }

    [Fact]
    public async Task A_step_the_runs_answer_does_not_hold_yet_offers_nothing()
    {
        await OpenStepAsync(s => s.Tickets[0], "implement");
        // As when a patch has just added the step, and the page read the plan after the actions.
        await Page.RouteAsync("**/runs/*/actions", async route =>
        {
            var response = await route.FetchAsync();
            var actions = System.Text.Json.Nodes.JsonNode.Parse(await response.TextAsync())!;
            actions["steps"]!.AsArray().RemoveAll(x => x!["step_id"]!.ToString() == "implement");
            await route.FulfillAsync(new() { Response = response, Body = actions.ToJsonString() });
        });
        await Page.ReloadAsync();

        await Steer.ClickAsync();
        await Expect(Item("Skip")).ToBeDisabledAsync();
        await Expect(Item("Skip")).ToContainTextAsync("the run has not yet said what it takes at implement");
    }

    [Fact]
    public async Task Re_plan_offers_only_planning_steps_and_a_refused_action_shows_the_engines_reason()
    {
        await OpenStepAsync(s => s.Tickets[0], "approve_spec");

        await Steer.ClickAsync();
        await Expect(Item("Grant attempts")).ToBeDisabledAsync();
        await Expect(Item("Grant attempts")).ToContainTextAsync("approve_spec uses no attempts");
        // Waiting at its gate: no breakpoint now.
        await Expect(Item("Pause before")).ToBeDisabledAsync();
        await Expect(Item("Pause before")).ToContainTextAsync("approve_spec is running or waiting; a breakpoint is set on a step before it starts");
        await Item("Re-plan…").ClickAsync();

        var target = Dialog.GetByLabel("Re-plan from");
        // Opened on a decision: the first step the engine would re-plan from is chosen, and no other kind is offered, agents
        // without planning authority (the fixer) included.
        await Expect(target).ToHaveValueAsync("plan.plan");
        await Expect(target.Locator("option")).ToHaveTextAsync(["plan.plan", "implement"]);
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("The run goes back to plan.plan to plan again");
        await Dialog.GetByLabel("Reason (required)").FillAsync("split the export into its own ticket");
        await Apply.ClickAsync();
        await Expect(Dialog.GetByRole(AriaRole.List, new() { Name = "Cancelled" })).ToContainTextAsync("approve_spec (waiting: gate)", new() { Timeout = 5_000 });
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Confirm", Exact = true }).ClickAsync();

        await Expect(Dialog.GetByRole(AriaRole.Status)).ToContainTextAsync("applied: continues at plan.plan", new() { Timeout = 5_000 });
        var o = Engine.Overrides[^1];
        Assert.Equal(("replan", "plan.plan", "split the export into its own ticket", "false"), (o.Key, o.StepId, o.Reason, o.Change["clean_up"]));
    }

    [Fact]
    public async Task Instructions_for_the_next_attempt_show_where_they_go_and_send_their_text()
    {
        await OpenStepAsync(s => s.Tickets[0], "implement");

        await Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true }).ClickAsync();
        // The product owner's name for it (LOG 573): editing the prompt adds instructions; the text is not replaced.
        await Expect(Dialog.Locator("option[value=instructions]")).ToHaveTextAsync("Edit prompt (adds instructions)");
        await Dialog.GetByLabel("Change").SelectOptionAsync("instructions");
        await Dialog.GetByLabel("Instructions for the next attempt").FillAsync("Keep <b>the</b> public API unchanged.");
        // Shown as text, where the prompt has it: after why the step runs again, before the run context and task.
        var preview = Dialog.GetByLabel("Where it goes in the prompt");
        await Expect(preview).ToContainTextAsync("## A person's instructions for this step\n\n- from you: Keep <b>the</b> public API unchanged.");
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("until the step next succeeds. The plan does not change");
        // implement is not protected.
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Protected step" })).ToHaveCountAsync(0);
        await Dialog.GetByLabel("Reason (optional)").FillAsync("the last attempt renamed a route");
        await Apply.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });

        var o = Assert.Single(Engine.Overrides);
        Assert.Equal(("instruct", "implement", "the last attempt renamed a route", "Keep <b>the</b> public API unchanged."), (o.Key, o.StepId, o.Reason, o.Change["text"]));

        // The step shows it as pending, as text: who gave it, when, and until when it lasts.
        var pending = Page.GetByRole(AriaRole.Region, new() { Name = "Pending instructions" });
        await Expect(pending).ToContainTextAsync("until the step next succeeds", new() { Timeout = 5_000 });
        await Expect(pending.GetByRole(AriaRole.List, new() { Name = "Instructions" })).ToHaveTextAsync(
            new System.Text.RegularExpressions.Regex(@"^from \S+, just now: Keep <b>the</b> public API unchanged\.$"));
    }

    [Fact]
    public async Task Instructions_to_a_protected_step_say_so_and_carry_the_protected_variant()
    {
        await OpenStepAsync(s => s.Tickets[2], "verify.fix.verify_fix");

        await Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true }).ClickAsync();
        await Dialog.GetByLabel("Change").SelectOptionAsync("instructions");
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Protected step" })).ToContainTextAsync("verify.fix.verify_fix is protected");
        await Dialog.GetByLabel("Instructions for the next attempt").FillAsync("F-1 is fixed by the retry in InvoiceClient.");
        await Dialog.GetByLabel("Reason (optional)").FillAsync("the verifier keeps declining a fixed finding");
        await Apply.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });

        // The console sends instruct; the API adds the variant the caller holds, which the core needs for a protected step.
        var o = Assert.Single(Engine.Overrides);
        Assert.Equal("instruct", o.Key);
        Assert.Contains(Model.Overrides.InstructProtected, o.Variants ?? []);
    }

    [Fact]
    public async Task Skip_says_where_the_run_goes_and_grant_attempts_what_the_budget_becomes()
    {
        await OpenStepAsync(s => s.Tickets[0], "implement");

        await Steer.ClickAsync();
        await Item("Skip").ClickAsync();
        await Dialog.GetByLabel("Outcome").SelectOptionAsync("implemented");
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("ending implemented, and the run goes on to verify.tests");
        await Dialog.GetByLabel("Reason (optional)").FillAsync("done by hand");
        await Apply.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });

        var o = Assert.Single(Engine.Overrides);
        Assert.Equal(("skip", "implement", "done by hand", "implemented"), (o.Key, o.StepId, o.Reason, o.Change["outcome"]));
    }

    [Fact]
    public async Task Grant_attempts_shows_the_budget_it_leaves()
    {
        await OpenStepAsync(s => s.Tickets[2], "verify.fix.verify_fix");

        await Steer.ClickAsync();
        await Item("Grant attempts").ClickAsync();
        await Dialog.GetByLabel("Attempts").FillAsync("2");
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("3 of 3 used, 5 allowed after this");
    }

    [Fact]
    public async Task Edit_step_starts_from_the_steps_limits_so_raising_one_keeps_the_others()
    {
        await OpenStepAsync(s => s.Tickets[0], "implement");

        await Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true }).ClickAsync();
        // Prefilled as the plan has them (implement's parameters, then its limits), so a set keeps what is not changed.
        await Expect(Dialog.GetByLabel("Parameters, as YAML")).ToHaveValueAsync("ticket_id:\n  expr: params.ticket_id");
        await Dialog.GetByLabel("Change").SelectOptionAsync("limits");
        var limits = Dialog.GetByLabel("Limits, as YAML");
        await Expect(limits).ToHaveValueAsync("questions:\n  max: 3\n  timeout: \"24h\"");
        await Expect(Apply).ToBeDisabledAsync();
        await limits.FillAsync(await limits.InputValueAsync() + "\nattempts: 4");
        await Expect(Dialog.GetByLabel("Patch")).ToContainTextAsync("op: set");
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "Consequence" })).ToContainTextAsync("From its next attempt, implement's limits become exactly what is below");
        await Expect(Dialog.GetByLabel("Now", new() { Exact = true })).ToHaveTextAsync("questions:\n  max: 3\n  timeout: \"24h\"");
        await Expect(Dialog.GetByLabel("After", new() { Exact = true })).ToHaveTextAsync("questions:\n  max: 3\n  timeout: \"24h\"\nattempts: 4");
        await Dialog.GetByLabel("Reason (optional)").FillAsync("it needs more tries");
        await Apply.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });

        var o = Assert.Single(Engine.Overrides);
        Assert.Equal(("amend", null, "it needs more tries"), (o.Key, o.StepId, o.Reason));
        Assert.Contains("    target: implement\n    field: limits\n    value:\n      questions:\n        max: 3\n        timeout: \"24h\"\n      attempts: 4\n", o.Change["patch"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_steer_the_engine_refuses_shows_why_in_place()
    {
        var s = await OpenStepAsync(s => s.Tickets[0], "implement");

        await Steer.ClickAsync();
        await Item("Pause before").ClickAsync();
        // The run ends while the form is open: the engine refuses what was valid when it opened.
        await Engine.RunWithAsync(s.Tickets[0], status: "completed", parentRunId: s.Epics[0], level: "ticket", parentStepId: "tickets.children_0");
        await Dialog.GetByLabel("Reason (optional)").FillAsync("try it");
        await Apply.ClickAsync();

        await Expect(Dialog.GetByRole(AriaRole.Alert)).ToContainTextAsync("the run has ended", new() { Timeout = 5_000 });
        await Expect(Dialog).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_steerer_sees_the_reason_the_api_or_the_engine_gives_for_each_action_refused()
    {
        UseWorld("none", roles: ["viewer", "steerer"]);
        await OpenStepAsync(s => s.Tickets[2], "verify.fix.verify_fix");

        await Steer.ClickAsync();
        await Expect(Item("Skip")).ToBeDisabledAsync();
        await Expect(Item("Skip")).ToContainTextAsync("verify.fix.verify_fix is protected: skipping it needs skip_protected");
        await Expect(Item("Grant attempts")).ToBeEnabledAsync();
        await Page.Keyboard.PressAsync("Escape");

        await Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true }).ClickAsync();
        await Expect(Dialog.Locator("option[value=instructions]")).ToHaveTextAsync("Edit prompt (adds instructions): verify.fix.verify_fix is protected: instructing it needs instruct_protected");
        await Expect(Dialog.Locator("option[value=role]")).ToContainTextAsync("may not use the change_role override: it needs one of the roles admin");
    }

    [Fact]
    public async Task A_run_whose_worker_is_down_offers_no_steering_and_says_so_until_it_answers()
    {
        Engine.WorkerDown = true;
        var s = await OpenStepAsync(s => s.Tickets[0], "implement");

        await Steer.ClickAsync();
        await Expect(Item("Skip")).ToBeDisabledAsync();
        await Expect(Item("Skip")).ToContainTextAsync("the run does not answer; its worker may be down");
        await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true })).ToBeDisabledAsync();

        Engine.WorkerDown = false;
        await Engine.TraceAsync(s.Tickets[0], "note", "implement", "the worker is back");
        await Expect(Item("Skip")).ToBeEnabledAsync(new() { Timeout = 10_000 });
    }

    /// <summary>
    /// Not a check: screenshots (docs/build/console-b2-results.md), dark at 1440 × 900, to <c>FF_SCREENS</c>: the go-to form
    /// with what it cancels, and Edit step's instructions with where they go in the prompt.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Screenshots_of_go_to_and_instructions()
    {
        var folder = Environment.GetEnvironmentVariable("FF_SCREENS") ?? Path.Combine(Path.GetTempPath(), "ff-screens");
        Directory.CreateDirectory(folder);
        await OpenStepAsync(s => s.Tickets[3], "implement");
        await Page.SetViewportSizeAsync(1440, 900);
        await Page.GetByRole(AriaRole.Button, new() { Name = "Dark theme" }).ClickAsync();
        async Task Shot(string name)
        {
            await Page.WaitForTimeoutAsync(800);
            await Page.ScreenshotAsync(new() { Path = Path.Combine(folder, $"{name}.png") });
        }

        await Steer.ClickAsync();
        await Item("Go to a step…").ClickAsync();
        await Dialog.GetByLabel("Continue from").SelectOptionAsync("plan.plan");
        await Dialog.GetByLabel("Clean up: reset the branch first").CheckAsync();
        await Dialog.GetByLabel("Reason (required)").FillAsync("the plan missed the export");
        await Apply.ClickAsync();
        await Expect(Dialog.GetByRole(AriaRole.Note, new() { Name = "To confirm" })).ToBeVisibleAsync(new() { Timeout = 5_000 });
        await Shot("steer-go-to");
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Dialog).ToHaveCountAsync(0);

        await Page.GetByRole(AriaRole.Button, new() { Name = "Edit step", Exact = true }).ClickAsync();
        await Dialog.GetByLabel("Change").SelectOptionAsync("instructions");
        await Dialog.GetByLabel("Instructions for the next attempt").FillAsync("CSV only: XLSX is out of scope for INV-4.\nKeep the public API unchanged; add the export as a new route.");
        await Dialog.GetByLabel("Reason (optional)").FillAsync("answered in the ticket");
        await Shot("steer-instructions");

        // Applied: the step page lists it as pending for the next attempt.
        await Apply.ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0, new() { Timeout = 5_000 });
        await Expect(Page.GetByRole(AriaRole.Region, new() { Name = "Pending instructions" })).ToBeVisibleAsync(new() { Timeout = 5_000 });
        await Shot("step-instructions-pending");
    }
}
