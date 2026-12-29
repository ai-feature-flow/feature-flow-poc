using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using Temporalio.Testing;

namespace FeatureFlow.Engine.Tests;

/// <summary>
/// Which declarative tracker updates a run's timeline makes due (docs/03 section 2.5), the root's work-item budget (F11),
/// and what a parent reads of a child's artifact index.
/// </summary>
public sealed class TrackerUpdateAndBudgetTests
{
    static LibrarySet Libraries(DiagnosticBag d) =>
        new(Library.Library.Open(Path.Combine(Repository.Root, "library", "std"), d)!,
            Library.Library.Open(Path.Combine(Repository.Root, "tests", "FeatureFlow.Integration.Tests", "libraries", "delivery"), d)!);

    static (RunCore? Core, IReadOnlyList<Diagnostic> Diagnostics) Start(string template, params (string Name, string Value)[] parameters) =>
        RunCore.Start(Libraries(new DiagnosticBag()), LibraryReference.TryParse(template)!,
            new RunInfo("run-1", ["acme/api"], parameters.ToDictionary(p => p.Name, p => YamlWriter.Read(p.Value))));

    static Plan Load(string template, params (string Name, string Value)[] parameters)
    {
        var (core, loaded) = Start(template, parameters);
        Assert.DoesNotContain(loaded, x => x.Blocks);
        return core!.Plan;
    }

    static List<string> Due(Plan plan, params TraceEntry[] trace) => TrackerUpdates.Due(plan, trace).Select(u => $"{u.StepId}:{u.Status}").ToList();

    [Fact]
    public void A_step_and_a_fragment_use_move_the_issue_on_start_and_on_an_exit()
    {
        var plan = Load("delivery:templates/tracked");

        Assert.Equal(["begin:in_progress"], Due(plan, new TraceEntry("started", "begin", "execution 1")));
        Assert.Equal(["deliver:code_review"], Due(plan, new TraceEntry("started", "deliver.say", "execution 1")));
        Assert.Equal(["deliver:done"], Due(plan, new TraceEntry("completed", "deliver.say") { Outcome = "inspected" }));
        Assert.Empty(Due(plan, new TraceEntry("completed", "begin") { Outcome = "inspected" }, new TraceEntry("escalated", "deliver.say")));
    }

    [Fact]
    public void Std_epic_delivery_moves_its_issue_to_done_only_when_the_epic_merges()
    {
        var plan = Load("std:templates/epic_delivery", ("epic_name", "billing"));

        Assert.Equal(["design:in_progress"], Due(plan, new TraceEntry("started", "design", "execution 1")));
        Assert.Equal(["deliver:done"], Due(plan, new TraceEntry("completed", "deliver.merge") { Outcome = "merged" }));
        Assert.Empty(Due(plan, new TraceEntry("completed", "deliver.merge") { Outcome = "declined" }, new TraceEntry("completed", "deliver.checks") { Outcome = "passed" }));
    }

    [Fact]
    public void A_for_each_over_a_list_known_only_at_run_time_does_not_start()
    {
        var (core, diagnostics) = Start("delivery:templates/items_at_run_time");

        Assert.Null(core);
        Assert.Contains(diagnostics, x => x.Blocks && x.Check == Checks.Expression && x.Message.Contains("plan.expand", StringComparison.Ordinal));

        // Loaded on its own, with no run, the same template only shows one representative branch.
        var d = new DiagnosticBag();
        var plan = PlanLoader.LoadTemplate(Libraries(d), LibraryReference.TryParse("delivery:templates/items_at_run_time")!, d);
        Assert.DoesNotContain(d, x => x.Blocks);
        Assert.False(plan!.AllSteps.Single(s => s.Id == "each").Container!.ItemsKnown);
    }

    static RunActivities Activities(IRecordStoreProvider records)
    {
        var instances = new Dictionary<string, IReadOnlyDictionary<string, IProvider>> { ["record_store"] = new Dictionary<string, IProvider> { ["one"] = records } };
        var providers = new ProviderSet(instances, new Dictionary<string, string> { ["record_store"] = "one" }, new Dictionary<string, string>());
        var installation = new InstallationConfig("localhost:7233", "default", "q", 5120, new Dictionary<string, ProviderTypeConfig>(),
            new ApiAuthConfig("local_token", null, "tester", []), 3, 10, "installation.yaml");
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "organisation.yaml");
        return new RunActivities(new EngineServices(providers, installation, organisation), null);
    }

    static RunRecord Run(string id, string? parent) => new(id, parent, "t", "running", "tester", [], false, DateTimeOffset.UnixEpoch, null);

    [Fact]
    public async Task A_retried_reservation_does_not_count_its_own_child_twice()
    {
        var records = new SqliteRecordStore(Path.Combine(Path.GetTempPath(), "ff-budget-" + Guid.NewGuid().ToString("N"), "records.db"));
        (await records.AppendAsync(new RecordBatch([Run("root", null), Run("root.a.1", "root"), Run("root.a.1.b.1", "root.a.1")]), TestContext.Current.CancellationToken)).Unwrap();
        var activities = Activities(records);
        var request = new WorkItemRequest(new WorkItemBudget("root", 3), 1, Run("root.c.1", "root"));

        var first = await new ActivityEnvironment().RunAsync(() => activities.ReserveWorkItemsAsync(request));
        var retried = await new ActivityEnvironment().RunAsync(() => activities.ReserveWorkItemsAsync(request));
        var another = await new ActivityEnvironment().RunAsync(() => activities.ReserveWorkItemsAsync(request with { Child = Run("root.d.1", "root") }));

        Assert.Null(first);
        Assert.Null(retried);
        Assert.Contains("it has 3", another, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_raise_recorded_on_the_root_counts_once_and_a_refused_one_or_another_runs_does_not()
    {
        var records = new SqliteRecordStore(Path.Combine(Path.GetTempPath(), "ff-budget-" + Guid.NewGuid().ToString("N"), "records.db"));
        (await records.AppendAsync(new RecordBatch([Run("root", null), Run("root.a.1", "root")]), TestContext.Current.CancellationToken)).Unwrap();
        var activities = Activities(records);
        // The child asks for more runs, against the budget its root passed down.
        Task<string?> Ask(int adding) => new ActivityEnvironment().RunAsync(() => activities.ReserveWorkItemsAsync(new WorkItemRequest(new WorkItemBudget("root", 1), adding)));
        async Task Record(string run, string id, string key, string result) =>
            (await records.AppendAsync(new RecordBatch(Overrides: [new OverrideRecord(run, id, key, "ada", "more", null, new Dictionary<string, string> { ["work_items"] = "2" }, result, DateTimeOffset.UnixEpoch,
                State: result == "sent" ? DeliveryStates.Sent : result.StartsWith("refused", StringComparison.Ordinal) ? DeliveryStates.Refused : DeliveryStates.Delivered)]),
                TestContext.Current.CancellationToken)).Unwrap();

        await Record("root", "o1", "raise_work_items", "sent");
        await Record("root", "o1", "raise_work_items", "refused: the run has ended");
        await Record("root", "o2", "grant_attempts", "applied");
        await Record("root.a.1", "o3", "raise_work_items", "applied");
        Assert.Contains("may create 1 descendant run", await Ask(1), StringComparison.Ordinal);

        await Record("root", "o4", "raise_work_items", "sent");
        await Record("root", "o4", "raise_work_items", "applied");
        Assert.Null(await Ask(2));
        Assert.Contains("may create 3 descendant run", await Ask(3), StringComparison.Ordinal);

        await Record("root", "o5", "raise_work_items", "applied");
        Assert.Null(await Ask(4));
    }

    [Fact]
    public void Std_epics_children_get_a_work_list_items_tracker_issue_when_it_names_one()
    {
        var core = Start("std:templates/epic_delivery", ("epic_name", "billing")).Core!;
        YNode Item(string name, string? issue) => YamlWriter.Read(
            $"{{ name: {name}, title: T, repositories: [acme/api], boundary: b, owns: [R1]{(issue is null ? "" : $", tracker_issue: \"{issue}\"")} }}");

        var (patch, error) = PlanExpansion.Build(core, "tickets.expand", core.StepSpec("tickets.expand", atStart: false).Spec!.Inputs, [Item("with_issue", "acme/api#7"), Item("without", null)]);

        Assert.Null(error);
        var withs = patch!.Changes.Select(c => (YMap)c.Step!["with"]!).ToList();
        Assert.Equal("acme/api#7", withs[0]["tracker_issue"]?.ScalarText());
        Assert.Null(withs[1]["tracker_issue"]);
        Assert.Equal(2, WorkItems.ChildSteps(patch));
    }

    [Fact]
    public void A_tracker_update_gives_up_within_two_minutes_even_if_each_try_hangs()
    {
        var tries = RunWorkflow.TrackerTries;

        Assert.Equal(5, tries.RetryPolicy!.MaximumAttempts);
        Assert.True(tries.StartToCloseTimeout <= TimeSpan.FromSeconds(30), $"each try may take {tries.StartToCloseTimeout}");
        Assert.True(tries.ScheduleToCloseTimeout <= TimeSpan.FromMinutes(2), $"all tries may take {tries.ScheduleToCloseTimeout}");
    }

    [Fact]
    public void A_roots_budget_is_its_templates_within_the_ceiling_or_the_ceiling_alone()
    {
        var project = Load("std:templates/project_delivery", ("project_name", "p"));
        var ticket = Load("std:templates/ticket_delivery", ("ticket_id", "T-1"));
        RunPolicy Ceiling(long? c) => new(3, 10, 200, null, null, [], WorkItemCeiling: c);

        Assert.Equal(20, WorkItems.Root("r", project, Ceiling(null))!.Limit);
        Assert.Equal(20, WorkItems.Root("r", project, Ceiling(30))!.Limit);
        Assert.Equal(5, WorkItems.Root("r", project, Ceiling(5))!.Limit);
        Assert.Equal(30, WorkItems.Root("r", ticket, Ceiling(30))!.Limit);
        Assert.Null(WorkItems.Root("r", ticket, Ceiling(null)));
    }

    [Fact]
    public void A_parent_consumes_its_childs_declared_artifacts_and_not_what_is_indexed_for_people()
    {
        static ArtifactRecord Indexed(string run, string step, int execution, string name, string reference) =>
            new(run, step, execution, name, null, reference, null, false, DateTimeOffset.UnixEpoch);

        var artifacts = RunActivities.ChildArtifacts("child",
        [
            Indexed("child", "plan", 1, "requirements", "sha256:old"),
            Indexed("child", "plan", 2, "requirements", "sha256:new"),
            Indexed("child", "implement", 1, ArtifactNames.Transcript(1), "sha256:transcript"),
            Indexed("child", "implement", 1, ArtifactNames.Prompt(1), "sha256:prompt"),
            Indexed("child", "", 1, ArtifactNames.PlanRevision, "sha256:revision"),
            Indexed("child.grandchild", "plan", 1, "contract", "sha256:grandchild"),
        ]);

        Assert.Equal(new Dictionary<string, string> { ["requirements"] = "sha256:new" }, artifacts);
    }
}
