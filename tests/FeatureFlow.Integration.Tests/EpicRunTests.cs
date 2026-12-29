using System.Text.Json.Nodes;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Integration.Tests;

/// <summary>
/// M3's second "done when": a std <c>epic_delivery</c> run with child tickets runs across several
/// continues-as-new, driven through the CLI. Its planner's work list becomes child runs by plan.expand.
/// </summary>
[Trait("Category", "Integration")]
public class EpicRunTests
{
    /// <summary>
    /// The epic's design, its ticket plan and each ticket's plan and claims, as std's validators accept them: one epic
    /// requirement, supported by one criterion per ticket, which that ticket owns, copies into its own plan (its
    /// <c>subject_id</c>) and claims a passing test for (its <c>ticket_id</c>), so the epic's trace reaches the tickets' tests.
    /// </summary>
    const string Script = """
        {
          "epic_delivery:design": { artifacts: {
            requirements: { schema: 1, scope: { kind: epic, id: billing }, requirements: [
              { id: E-1, title: Invoices are complete, behaviour: Every invoice has its totals and export., supports_reason: The epic's goal } ] },
            contract: "---\nscope_kind: epic\nscope_id: billing\n---\n# Scope\n\nBilling.\n\n# Components and responsibilities\n\nThe API.\n\n# Contracts\n\nNone.\n\n# Data and control flow\n\nNone.\n\n# Failure handling\n\nNone.\n\n# Decisions\n\nNone.\n" } },
          "epic_delivery:tickets.plan": [{
            outcome: planned,
            outputs: { needs_integration: false },
            artifacts: {
              work_list: { schema: 1, level: ticket, items: [
                { name: invoice_totals, title: Totals, repositories: [acme/api], boundary: totals only, owns: [AC-invoice_totals] },
                { name: invoice_export, title: Export, repositories: [acme/api], boundary: export only, owns: [AC-invoice_export], depends_on: [invoice_totals] },
                { name: invoice_audit, title: Audit, repositories: [acme/api], boundary: audit only, owns: [AC-invoice_audit] },
                { name: invoice_tax, title: Tax, repositories: [acme/api], boundary: tax only, owns: [AC-invoice_tax] },
                { name: invoice_email, title: Email, repositories: [acme/api], boundary: email only, owns: [AC-invoice_email] },
                { name: invoice_pdf, title: PDF, repositories: [acme/api], boundary: pdf only, owns: [AC-invoice_pdf] } ] },
              child_requirements: { schema: 1, scope: { kind: epic, id: billing }, acceptance_criteria: [
                { id: AC-invoice_totals, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_totals }, supports: [{ artifact: requirements, requirement: E-1 }] },
                { id: AC-invoice_export, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_export }, supports: [{ artifact: requirements, requirement: E-1 }] },
                { id: AC-invoice_audit, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_audit }, supports: [{ artifact: requirements, requirement: E-1 }] },
                { id: AC-invoice_tax, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_tax }, supports: [{ artifact: requirements, requirement: E-1 }] },
                { id: AC-invoice_email, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_email }, supports: [{ artifact: requirements, requirement: E-1 }] },
                { id: AC-invoice_pdf, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_pdf }, supports: [{ artifact: requirements, requirement: E-1 }] } ] } }
          }],
          "ticket_delivery:plan.plan": { artifacts: {
            requirements: { schema: 1, scope: { kind: ticket, id: "${subject_id}" }, requirements: [
              { id: R-1, title: The part works, behaviour: The part works., supports_reason: The ticket's own behaviour } ] },
            delivery_plan: { schema: 1, scope: { kind: ticket, id: "${subject_id}" }, acceptance_criteria: [
              { id: "AC-${subject_id}", title: A part of invoices works, behaviour: The part works.,
                supports: [{ artifact: parent/requirements, requirement: E-1 }, { artifact: requirements, requirement: R-1 }],
                verification: [{ id: unit, kind: parsed_test, repository: acme/api, tier: unit, semantic_review: required }] } ] } } },
          "ticket_delivery:implement": { delay: 4s, artifacts: { implementation_claims: { schema: 1, claims: [
            { criterion: "AC-${ticket_id}", verification: unit, tests: [{ repository: acme/api, tier: unit, id: Adds, change: new }] } ] } } }
        }
        """;

    [Fact]
    public async Task An_epic_with_children_runs_across_several_continues_as_new()
    {
        await using var h = await Harness.StartAsync("epic", Script, autoApprove: true, policy: "  merge: { default_branch: { engine_may_merge: [acme/api] } }");
        var id = h.Start("std:templates/epic_delivery", "--param", "epic_name=billing", "--param", "engine_can_merge=true",
            "--repo", "acme/api", "--continue-as-new-events", "100");

        // The ticket plan approval asks no auto-resolution, so a person approves it through the CLI.
        var waitId = await h.WaitForWaitAsync(id, TimeSpan.FromMinutes(2));
        Assert.True(waitId is not null, (await h.ShowAsync(id)).ToJsonString());
        var (exit, _, error) = h.Cli("answer", id, waitId!, "approved");
        Assert.True(exit == 0, error + (await h.ShowAsync(id)).ToJsonString());

        var (endExit, end, _) = h.Cli("wait", id, "--timeout", "240");
        var view = await h.ShowAsync(id);
        var childViews = string.Join("\n", await Task.WhenAll(view["children"]!.AsArray().Select(async c => (await h.ShowAsync(c!["run_id"]!.ToString())).ToJsonString())));
        Assert.True((endExit, end.Trim()) == (0, $"run {id} completed"), view.ToJsonString() + "\n" + childViews);

        var children = view["children"]!.AsArray();
        Assert.Equal(6, children.Count);
        Assert.All(children, c => Assert.Equal("completed", c!["status"]!.ToString()));
        foreach (var name in Enumerable.Range(0, 6).Select(i => $"tickets.children_{i}"))
            Assert.Single(view["timeline"]!.AsArray(), e => e!["kind"]!.ToString() == "completed" && e["step_id"]!.ToString() == name);

        // invoice_export depends on invoice_totals: it starts after that has merged, and its work branch from
        // that merge or, as an independent ticket may merge in between, a later commit of the epic's branch.
        var timeline = view["timeline"]!.AsArray().Select(e => (e!["kind"]!.ToString(), e["step_id"]?.ToString())).ToList();
        Assert.InRange(timeline.IndexOf(("completed", "tickets.children_0")), 0, timeline.IndexOf(("started", "tickets.children_1")));
        async Task<List<string>> DetailsAsync(int child) =>
            (await h.ShowAsync($"{id}.tickets.children_{child}.1"))["timeline"]!.AsArray().Select(e => e!["detail"]?.ToString() ?? "").ToList();
        var merged = Assert.Single(await DetailsAsync(0), d => d.Contains("into ff/epic/billing", StringComparison.Ordinal) && d.Contains("merged ", StringComparison.Ordinal));
        var created = Assert.Single(await DetailsAsync(1), d => d.Contains("created branch ff/ticket/invoice_export", StringComparison.Ordinal));
        var line = new List<string>();
        var repo = new RepoRef(Harness.RepoName);
        for (var at = h.Forge.Resolve(repo, "ff/epic/billing"); at is not null; at = h.Forge.GetCommit(repo, at).Parents.FirstOrDefault())
            line.Add(at[..10]);
        Assert.InRange(line.IndexOf(created.Split(" at ")[1][..10]), 0, line.IndexOf(merged.Split(" as ")[1][..10]));

        var runs = await h.RunsOfAsync(id);
        var final = await h.Client.GetWorkflowHandle(id).QueryAsync<RunView>(RunWorkflowNames.View, []);
        Assert.True(runs.Count >= 4, $"{runs.Count} run(s): expected at least 3 continues-as-new");
        Assert.Equal(runs.Count - 1, final.HandOvers.Count);
        Assert.Equal(final.HandOvers.Count, view["timeline"]!.AsArray().Count(e => e!["kind"]!.ToString() == "continued_as_new"));
        Assert.True(final.HandOvers.Count(o => o.RunningChildren > 0) >= 1,
            "no hand-over happened while children ran: " + string.Join("; ", final.HandOvers));
        Assert.All(final.HandOvers, o => Assert.Equal(0, o.InFlightActivities));
        var taskFailures = await h.WorkflowTaskFailuresAsync(id);
        Assert.True(taskFailures.Count == 0, "C5: workflow task failures: " + string.Join("; ", taskFailures));

        await h.RecordHistoryAsync(id, "epic_delivery");
        await h.RecordHistoryAsync(children[0]!["run_id"]!.ToString(), "epic_delivery_child");
    }

    /// <summary>
    /// One ticket's epic. Its ticket planner also changes the epic's plan: an analysis of the epic's branch before the tickets.
    /// </summary>
    const string OneTicket = """
        {
          "epic_delivery:design": { artifacts: {
            requirements: { schema: 1, scope: { kind: epic, id: billing }, requirements: [
              { id: E-1, title: Invoices are complete, behaviour: Every invoice has its totals., supports_reason: The epic's goal } ] },
            contract: "---\nscope_kind: epic\nscope_id: billing\n---\n# Scope\n\nBilling.\n\n# Components and responsibilities\n\nThe API.\n\n# Contracts\n\nNone.\n\n# Data and control flow\n\nNone.\n\n# Failure handling\n\nNone.\n\n# Decisions\n\nNone.\n" } },
          "epic_delivery:tickets.plan": {
            outcome: planned,
            outputs: { needs_integration: false },
            artifacts: {
              work_list: { schema: 1, level: ticket, items: [
                { name: invoice_totals, title: Totals, repositories: [acme/api], boundary: totals only, owns: [AC-invoice_totals] } ] },
              child_requirements: { schema: 1, scope: { kind: epic, id: billing }, acceptance_criteria: [
                { id: AC-invoice_totals, title: A part of invoices works, behaviour: The part works., owner: { kind: ticket, id: invoice_totals }, supports: [{ artifact: requirements, requirement: E-1 }] } ] } },
            patch: {
              api_version: feature-flow/v1, kind: patch,
              metadata: { proposed_by: { type: agent, step_id: tickets.plan }, reason: "the branch is analysed before the tickets" },
              base_revision: 1, resume_at: tickets.analyse_first,
              changes: [{ op: insert, after: tickets.plan, step: { id: analyse_first, action: analysis.run, routes: { passed: validate, failed: { escalate: true } } } }]
            }
          },
          "ticket_delivery:plan.plan": { artifacts: {
            requirements: { schema: 1, scope: { kind: ticket, id: "${subject_id}" }, requirements: [
              { id: R-1, title: The part works, behaviour: The part works., supports_reason: The ticket's own behaviour } ] },
            delivery_plan: { schema: 1, scope: { kind: ticket, id: "${subject_id}" }, acceptance_criteria: [
              { id: "AC-${subject_id}", title: A part of invoices works, behaviour: The part works.,
                supports: [{ artifact: parent/requirements, requirement: E-1 }, { artifact: requirements, requirement: R-1 }],
                verification: [{ id: unit, kind: parsed_test, repository: acme/api, tier: unit, semantic_review: required }] } ] } } },
          "ticket_delivery:implement": { artifacts: { implementation_claims: { schema: 1, claims: [
            { criterion: "AC-${ticket_id}", verification: unit, tests: [{ repository: acme/api, tier: unit, id: Adds, change: new }] } ] } } }
        }
        """;

    const string Autonomous = """
          planning: { levels: { epic: autonomous, ticket: autonomous } }
          merge: { default_branch: { engine_may_merge: [acme/api] } }
        """;

    static string StartOneTicket(Harness h, params string[] args) =>
        h.Start("std:templates/epic_delivery", ["--param", "epic_name=billing", "--param", "engine_can_merge=true", "--repo", "acme/api", .. args]);

    /// <summary>
    /// Epics and tickets autonomous (docs/05 section 6): from planning to the merge into the parent branch, with a change of
    /// plan on the way, no run of the tree waits for a person, though no approval rule allows auto-resolution; and the
    /// timeline shows each approval and change made without one, and why.
    /// </summary>
    [Fact]
    public async Task An_autonomous_epic_plans_changes_its_plan_and_merges_with_no_person()
    {
        await using var h = await Harness.StartAsync("autonomous", OneTicket, policy: Autonomous);
        var id = StartOneTicket(h);

        var (exit, end, _) = h.Cli("wait", id, "--timeout", "90");
        var epic = await ShowAllAsync(h, id);
        Assert.True((exit, end.Trim()) == (0, $"run {id} completed"), epic.ToJsonString());
        var ticket = await ShowAllAsync(h, Assert.Single(epic["children"]!.AsArray())!["run_id"]!.ToString());

        Assert.All([epic, ticket], run => Assert.Empty(run["waits"]!.AsArray()));
        const string why = "without a person (policy.planning.levels.{0} is autonomous)";
        Assert.Equal($"revision 2, by agent, {why.Replace("{0}", "epic", StringComparison.Ordinal)}: the branch is analysed before the tickets", Detail(epic, "patch_applied", "tickets.plan"));
        Assert.Equal($"approved by policy, {why.Replace("{0}", "epic", StringComparison.Ordinal)}", Detail(epic, "auto_resolved", "tickets.approve"));
        Assert.Equal($"approved by policy, {why.Replace("{0}", "ticket", StringComparison.Ordinal)}", Detail(ticket, "auto_resolved", "approve_spec"));
        Assert.Contains("tickets.analyse_first", Harness.StartedSteps(epic));
        Assert.Contains("deliver.merge", Harness.StartedSteps(epic));

        static string Detail(JsonNode run, string kind, string step) =>
            Assert.Single(run["timeline"]!.AsArray(), e => e!["kind"]!.ToString() == kind && e["step_id"]?.ToString() == step)!["detail"]!.ToString();
    }

    /// <summary>Whoever starts the run may only make it stricter: with <c>--approve-plans</c> the epic's change and list wait, and so does its ticket's plan.</summary>
    [Fact]
    public async Task A_run_started_with_approve_plans_waits_for_a_person_at_every_level()
    {
        await using var h = await Harness.StartAsync("approve-plans", OneTicket, policy: Autonomous);
        var id = StartOneTicket(h, "--approve-plans");

        await AnswerNextAsync(id, "tickets.plan", "approve");
        await AnswerNextAsync(id, "tickets.approve", "approved");
        var child = $"{id}.tickets.children_0.1";
        await AnswerNextAsync(child, "approve_spec", "rejected");
        h.Cli("abort", id);

        async Task AnswerNextAsync(string run, string step, string answer)
        {
            var deadline = DateTime.UtcNow.AddMinutes(1);
            JsonNode? wait = null;
            while (wait is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
                if (h.Cli("show", run).Exit == 0)
                    wait = (await h.ShowAsync(run))["waits"]!.AsArray().FirstOrDefault();
            }

            Assert.Equal(step, wait?["step_id"]?.ToString());
            var (exit, _, error) = h.Cli("answer", run, wait!["wait_id"]!.ToString(), answer);
            Assert.True(exit == 0, error);
            while (DateTime.UtcNow < deadline && (await h.ShowAsync(run))["waits"]!.AsArray().Any(w => w!["wait_id"]!.ToString() == wait["wait_id"]!.ToString()))
                await Task.Delay(200);
        }
    }

    /// <summary>The run as the API shows it, its closed waits included.</summary>
    static async Task<JsonNode> ShowAllAsync(Harness h, string id)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", await File.ReadAllTextAsync(h.TokenFile));
        return JsonNode.Parse(await http.GetStringAsync($"{h.Api}/runs/{id}"))!;
    }
}
