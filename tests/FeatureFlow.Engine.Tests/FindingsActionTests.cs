using System.Text;
using FeatureFlow.Engine.Actions;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Engine.Tests;

/// <summary>
/// <c>findings.record</c> and <c>findings.triage</c> (docs/04 section 11) on the in-memory world with the SQLite record
/// store: fingerprint matching, re-raises and <c>reopen_on</c>, children's ledgers, retries, external sources, triage and
/// its validation, posted declines, and the <c>findings</c> namespace each action returns.
/// </summary>
public sealed class FindingsActionTests : IAsyncDisposable
{
    const string File = "src/Orders.cs";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    readonly ActionWorld world;
    readonly InMemoryFindingsSource source;
    readonly CountingRecords records;

    public FindingsActionTests()
    {
        InMemoryFindingsSource? made = null;
        CountingRecords? counting = null;
        world = new ActionWorld(new Dictionary<string, string> { ["README.md"] = "# api\n", [File] = "class Orders { void Add() { if (x) { } } }\n", ["src/Other.cs"] = "class Other {}\n" },
            findingsSource: store => made = new InMemoryFindingsSource(store), recordStore: inner => counting = new CountingRecords(inner));
        source = made!;
        records = counting!;
        world.CommitWork("notes.md", "work starts");
    }

    public ValueTask DisposeAsync() => world.DisposeAsync();

    /// <summary>The engine's record store, counting the queries the actions make; the tests' own reads go past it.</summary>
    sealed class CountingRecords(IRecordStoreProvider inner) : IRecordStoreProvider
    {
        int queries;

        public int Queries => queries;

        public ProviderDescription Describe() => inner.Describe();
        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => inner.CheckAsync(cancellationToken);
        public Task<ProviderResult<Unit>> AppendAsync(RecordBatch records, CancellationToken cancellationToken) => inner.AppendAsync(records, cancellationToken);

        public Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref queries);
            return inner.QueryAsync<T>(queryName, parameters, cancellationToken);
        }
    }

    static ReportedFinding Finding(string rule = "null-check", bool blocking = true, string basis = FindingBases.Reasoned, string file = File, string snippet = "if (x) { }") =>
        new(rule, $"Title {rule}", "Description", "high", blocking, basis, new FindingLocation("acme/api", file, "Orders.Add", snippet), "Check x");

    /// <summary>A reviewer step's <c>findings_report</c> in the run's artifacts, as the workflow would list it.</summary>
    async Task Reviewed(string stepId, params ReportedFinding[] findings) => await Produced(stepId, "findings_report", ArtifactShapes.WriteLibrary(new FindingsReport(1, findings)));

    /// <summary>An artifact a step produced; by default it replaces earlier ones of the name, so a test's latest is the one read.</summary>
    async Task Produced(string stepId, string name, string content, bool keepOthers = false)
    {
        var reference = (await world.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)), Ct)).Unwrap();
        world.Artifacts.RemoveAll(a => a.Name == name && (!keepOthers || a.StepId == stepId));
        world.Artifacts.Add(new ArtifactEntry(stepId, name, "std:artifact_types/" + (name.StartsWith("fix_verification", StringComparison.Ordinal) ? "triage" : name), reference.Id));
    }

    async Task Triaged(string stepId, params TriageEntry[] entries) => await Produced(stepId, "triage", ArtifactShapes.WriteLibrary(new Triage(1, entries)));

    Task<ActionResult> Record(string reopenOn = "code_change", string stepId = "review.record", string source = "findings_report") =>
        world.RunAsync("findings.record", $"{{ source: {source}, reopen_on: {reopenOn} }}", stepId);

    Task<ActionResult> Triage(string from = "triage", string stepId = "apply_triage", bool postDeclines = true, string? states = null) =>
        world.RunAsync("findings.triage", $"{{ from: {from}, post_declines: {(postDeclines ? "true" : "false")}{(states is null ? "" : ", states: " + states)} }}", stepId);

    async Task<IReadOnlyList<FindingRecord>> Ledger(string? runId = null) =>
        (await world.Records.QueryAsync<FindingRecord>(Queries.Findings, new Dictionary<string, string> { ["run_id"] = runId ?? world.RunId }, Ct)).Unwrap();

    async Task<IReadOnlyList<FindingEventRecord>> History(FindingRecord f) =>
        (await world.Records.QueryAsync<FindingEventRecord>(Queries.FindingEvents, new Dictionary<string, string> { ["run_id"] = f.RunId, ["finding_id"] = f.FindingId }, Ct)).Unwrap();

    static long Output(ActionResult result, string name) => Convert.ToInt64(YamlWriter.ReadPlain(result.Report!.Outputs[name]), System.Globalization.CultureInfo.InvariantCulture);

    static void Outcome(ActionResult result, string outcome) =>
        Assert.True(result.Report?.Outcome == outcome, $"expected {outcome}, got {result.Kind} {result.Report?.Outcome} {result.Reason} {string.Join(" | ", result.Events)}");

    /// <summary>A fixer's commit, in a file of its own, so the finding's file is unchanged by it.</summary>
    string Fixer() => world.CommitWork($"fixes/{Guid.NewGuid():N}.md", "a fix");

    /// <summary>Fixes the finding by a fixer's commit and a triage, as the fix loop's fixer and verifier would.</summary>
    async Task Fix(FindingRecord f, string stepId)
    {
        Fixer();
        await Triaged(stepId, new TriageEntry(f.FindingId, FindingStates.Fixed, "fixed"));
        Outcome(await Triage(stepId: stepId + ".apply"), "applied");
    }

    // ---- findings.record ----

    [Fact]
    public async Task A_reviewers_finding_is_recorded_open_with_its_history_and_the_namespace_counts_it()
    {
        await Reviewed("review.assess", Finding(), Finding("style", blocking: false, basis: FindingBases.Demonstrated, snippet: "void Add()"));

        var result = await Record();

        Outcome(result, "recorded");
        Assert.Equal((2L, 0L, 0L, 0L), (Output(result, "new"), Output(result, "reraised"), Output(result, "reopened"), Output(result, "repeat_fixes")));
        var ledger = await Ledger();
        Assert.Equal(2, ledger.Count);
        Assert.All(ledger, f => Assert.Equal((FindingStates.Open, "review.assess", world.Work), (f.State, f.Source, f.RaisedRevision)));
        var first = ledger.Single(f => f.Finding.Rule == "null-check");
        Assert.Equal(Fingerprints.LedgerId(world.RunId, Fingerprints.Of(Finding())), first.FindingId);
        var raised = Assert.Single(await History(first));
        Assert.Equal((FindingEventKinds.Raised, "review.assess", "review.record"), (raised.Kind, raised.Actor, raised.StepId));
        Assert.Equal(2, result.Findings!["open"]);
        Assert.Equal(1, result.Findings["open_blocking"]);
        Assert.Equal(1, result.Findings["open_demonstrated"]);
    }

    [Fact]
    public async Task The_same_finding_raised_again_is_a_re_raise_not_a_new_finding_and_line_moves_do_not_matter()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Reviewed("review.assess", Finding(snippet: "\n  if (x)   {   }  \n\n"));

        var again = await Record();

        Assert.Equal((0L, 1L), (Output(again, "new"), Output(again, "reraised")));
        var finding = Assert.Single(await Ledger());
        Assert.Equal((FindingStates.Open, 1), (finding.State, finding.Reraises));
        Assert.Equal([FindingEventKinds.Raised, FindingEventKinds.Reraised], (await History(finding)).Select(e => e.Kind));
    }

    [Fact]
    public async Task A_fixed_finding_re_raised_on_unchanged_code_stays_fixed_by_default_and_counts_as_reraised_unchanged()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Fix(Assert.Single(await Ledger()), "verify");
        await Reviewed("review.assess", Finding());

        var again = await Record();

        Assert.Equal((1L, 0L), (Output(again, "reraised"), Output(again, "reopened")));
        var finding = Assert.Single(await Ledger());
        Assert.Equal((FindingStates.Fixed, true), (finding.State, finding.ReraisedUnchanged));
        Assert.Equal(1, again.Findings!["reraised_unchanged"]);
        Assert.Equal(0, again.Findings["open_blocking"]);
        Assert.False((await History(finding)).Last().CodeChanged);
    }

    [Fact]
    public async Task A_fixed_finding_re_raised_after_its_file_changed_reopens_with_code_change()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Fix(Assert.Single(await Ledger()), "verify");
        world.CommitWork(File, "class Orders { void Add() { if (x) { } return; } }\n");
        await Reviewed("review.assess", Finding());

        var again = await Record();

        Assert.Equal((1L, 1L), (Output(again, "reraised"), Output(again, "reopened")));
        var finding = Assert.Single(await Ledger());
        Assert.Equal((FindingStates.Open, 1, 1, world.Work), (finding.State, finding.Reopens, finding.Fixes, finding.RaisedRevision));
        var reopened = (await History(finding)).Last();
        Assert.Equal((FindingEventKinds.Reopened, true), (reopened.Kind, reopened.CodeChanged));
        Assert.Equal(1, again.Findings!["open_blocking"]);
    }

    [Fact]
    public async Task A_change_to_another_file_is_not_a_change_at_the_finding()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Fix(Assert.Single(await Ledger()), "verify");
        world.CommitWork("src/Other.cs", "class Other { int y; }\n");
        await Reviewed("review.assess", Finding());

        var again = await Record();

        Assert.Equal(0L, Output(again, "reopened"));
        Assert.Equal(FindingStates.Fixed, Assert.Single(await Ledger()).State);
    }

    [Theory]
    [InlineData("always", false, FindingStates.Open)]
    [InlineData("never", true, FindingStates.Declined)]
    [InlineData("code_change", true, FindingStates.Open)]
    [InlineData("code_change", false, FindingStates.Declined)]
    public async Task Reopen_on_decides_whether_a_re_raised_declined_finding_reopens(string reopenOn, bool changeTheFile, string expected)
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Triaged("triager", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Declined, "out of scope"));
        Outcome(await Triage(stepId: "triager.apply"), "applied");
        if (changeTheFile)
            world.CommitWork(File, "class Orders { }\n");
        await Reviewed("review.assess", Finding());

        await Record(reopenOn);

        Assert.Equal(expected, Assert.Single(await Ledger()).State);
    }

    // ---- same_as (LOG 511) ----

    /// <summary>A finding declined by a triager, then raised again in other words: another rule and snippet, naming it in same_as.</summary>
    async Task<FindingRecord> DeclinedThenRepeated()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var declined = Assert.Single(await Ledger());
        await Triaged("fix.triage", new TriageEntry(declined.FindingId, FindingStates.Declined, "by design"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");
        await Reviewed("review.assess", Finding("maintainability", snippet: "class Orders") with { SameAs = declined.FindingId });
        return declined;
    }

    [Fact]
    public async Task A_finding_naming_a_declined_finding_in_same_as_is_that_finding_and_stays_declined_on_unchanged_code()
    {
        var declined = await DeclinedThenRepeated();

        var again = await Record();

        Assert.Equal((0L, 1L, 0L), (Output(again, "new"), Output(again, "reraised"), Output(again, "reopened")));
        var finding = Assert.Single(await Ledger());
        Assert.Equal((declined.FindingId, FindingStates.Declined, 1, File), (finding.FindingId, finding.State, finding.Reraises, finding.Finding.Location.File));
        Assert.Equal(declined.Finding.Title, finding.Finding.Title);
        Assert.Null(finding.Finding.SameAs);
    }

    [Fact]
    public async Task A_same_as_naming_a_finding_in_another_file_stops_the_step_and_changes_nothing()
    {
        var declined = await DeclinedThenRepeated();
        await Reviewed("review.assess", Finding("maintainability", file: "src/Other.cs", snippet: "class Other") with { SameAs = declined.FindingId });

        var result = await Record();

        Assert.Equal(StepOutcome.CannotAnswer, result.Kind);
        Assert.Contains($"is same_as {declined.FindingId}, which is in acme/api {File}", result.Reason, StringComparison.Ordinal);
        Assert.Equal(0, Assert.Single(await Ledger()).Reraises);
    }

    [Fact]
    public async Task A_finding_naming_a_declined_finding_in_same_as_reopens_it_when_its_code_changed()
    {
        await DeclinedThenRepeated();
        world.CommitWork(File, "class Orders { void Add() { if (x) { } return; } }\n");

        var again = await Record();

        Assert.Equal((1L, 1L), (Output(again, "reraised"), Output(again, "reopened")));
        Assert.Equal(FindingStates.Open, Assert.Single(await Ledger()).State);
    }

    [Fact]
    public async Task A_same_as_naming_no_ledger_finding_stops_the_step_and_records_nothing()
    {
        await Reviewed("review.assess", Finding() with { SameAs = "F-0000000000" });

        var result = await Record();

        Assert.Equal(StepOutcome.CannotAnswer, result.Kind);
        Assert.Contains("same_as F-0000000000, which is not a finding", result.Reason, StringComparison.Ordinal);
        Assert.Empty(await Ledger());
    }

    [Fact]
    public async Task Findings_of_one_report_naming_the_same_ledger_finding_are_recorded_once()
    {
        var declined = await DeclinedThenRepeated();
        await Reviewed("review.assess", Finding("maintainability", snippet: "class Orders") with { SameAs = declined.FindingId },
            Finding("convention", snippet: "void Add()") with { SameAs = declined.FindingId }, Finding());

        var again = await Record();

        Assert.Equal((0L, 1L), (Output(again, "new"), Output(again, "reraised")));
        Assert.Equal(1, Assert.Single(await Ledger()).Reraises);
        Assert.Equal(2, again.Events.Count(e => e.Contains("recorded once", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_finding_reopened_after_two_fixes_is_a_repeat_fix()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        for (var round = 1; round <= 2; round++)
        {
            await Fix(Assert.Single(await Ledger()), $"verify{round}");
            world.CommitWork(File, $"class Orders {{ int round{round}; }}\n");
            await Reviewed("review.assess", Finding());
            var again = await Record();
            Assert.Equal(round == 2 ? 1L : 0L, Output(again, "repeat_fixes"));
            Assert.Equal(round == 2 ? 1L : 0L, again.Findings!["repeat_fixes"]);
        }

        Assert.Equal((FindingStates.Open, 2, 2), (Assert.Single(await Ledger()).State, (await Ledger())[0].Fixes, (await Ledger())[0].Reopens));
    }

    [Fact]
    public async Task A_retried_record_changes_nothing_more_and_reports_the_same()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Fix(Assert.Single(await Ledger()), "verify");
        world.CommitWork(File, "class Orders { }\n");
        await Reviewed("review.assess", Finding(), Finding("other", snippet: "class Orders"));
        var call = world.Call("findings.record", "review.record", 9, "{ source: findings_report, reopen_on: code_change }");

        var first = await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);
        var retried = await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);

        Assert.Equal(first.Report!.Outputs, retried.Report!.Outputs);
        Assert.Equal((1L, 1L, 1L), (Output(retried, "new"), Output(retried, "reraised"), Output(retried, "reopened")));
        var reopened = (await Ledger()).Single(f => f.Finding.Rule == "null-check");
        Assert.Equal((1, 1), (reopened.Reraises, reopened.Reopens));
        Assert.Single(await History(reopened), e => e.Key == call.Step.IdempotencyKey);
    }

    [Fact]
    public async Task A_parents_review_re_raises_a_childs_finding_in_the_childs_ledger()
    {
        var child = world.RunId + ".implement.1";
        var at = DateTimeOffset.UtcNow;
        (await world.Records.AppendAsync(new RecordBatch(Runs:
        [
            new RunRecord(world.RunId, null, "epic_delivery", "running", "me", ["acme/api"], false, at, null),
            new RunRecord(child, world.RunId, "ticket_delivery", "completed", "me", ["acme/api"], false, at, null),
        ]), Ct)).Unwrap();
        var fingerprint = Fingerprints.Of(Finding());
        var childsId = Fingerprints.LedgerId(child, fingerprint);
        (await world.Records.AppendAsync(new RecordBatch(Findings:
            [new FindingRecord(child, childsId, fingerprint, Finding(), "child.review", null, FindingStates.Fixed, world.Work, world.Work, 0, 1, 0, false, at)]), Ct)).Unwrap();
        await Reviewed("review.assess", Finding());

        var result = await Record();

        Assert.Equal((0L, 1L, 0L), (Output(result, "new"), Output(result, "reraised"), Output(result, "reopened")));
        var finding = Assert.Single(await Ledger());
        Assert.Equal((child, childsId, 1), (finding.RunId, finding.FindingId, finding.Reraises));
        Assert.Empty(await Ledger(world.RunId + ".other"));
    }

    [Fact]
    public async Task A_recorder_reads_the_report_the_workflow_ranked_first_not_the_first_step_by_id()
    {
        await Reviewed("verify.review.review_0.assess", Finding("from-0"));
        await Produced("verify.review.review_1.assess", "findings_report", ArtifactShapes.WriteLibrary(new FindingsReport(1, [Finding("from-1")])), keepOthers: true);
        // As the workflow ranks them for the second branch's recorder: its own branch's first.
        world.Artifacts[0] = world.Artifacts[0] with { Rank = 1 };

        await Record(stepId: "verify.review.review_1.record");

        Assert.Equal("from-1", Assert.Single(await Ledger()).Finding.Rule);
    }

    [Theory]
    [InlineData("schema: 1\nfindings:\n  - { rule: r, title: t, description: d, severity: urgent, blocking: true, basis: reasoned, location: { repository: acme/api, file: a.cs } }", "severity")]
    [InlineData("schema: 1\nfindings:\n  - { rule: r, title: t, description: d, severity: high, blocking: true, basis: reasoned }", "location")]
    [InlineData("{ fake: placeholder }", "findings must be a list")]
    [InlineData("not: [valid", "does not parse")]
    public async Task A_report_that_is_not_a_findings_report_stops_the_step_for_a_person(string content, string expected)
    {
        await Produced("review.assess", "findings_report", content);

        var result = await Record();

        Assert.Equal(StepOutcome.CannotAnswer, result.Kind);
        Assert.Contains(expected, result.Reason, StringComparison.Ordinal);
        Assert.Empty(await Ledger());
    }

    [Fact]
    public async Task A_source_that_is_neither_an_artifact_nor_a_provider_stops_the_step_for_a_person()
    {
        var result = await Record(source: "sonarcloud");

        Assert.Equal(StepOutcome.CannotAnswer, result.Kind);
        Assert.Contains("neither an artifact", result.Reason, StringComparison.Ordinal);
    }

    // ---- External sources ----

    [Fact]
    public async Task An_external_review_is_requested_once_polled_until_ready_and_recorded_from_the_source()
    {
        source.Review(world.Repo, world.Work!, new FindingsReport(1, [Finding("copilot")]), pollsUntilReady: 3);

        var result = await Record(source: "one");

        Outcome(result, "recorded");
        Assert.Equal(1, source.Requests);
        var finding = Assert.Single(await Ledger());
        Assert.Equal(("copilot", "one"), (finding.Finding.Rule, finding.Source));
        Assert.Equal(1, result.Findings!["open_blocking"]);
    }

    [Fact]
    public async Task A_source_that_cannot_review_is_unavailable_and_records_nothing()
    {
        var result = await Record(source: "one");

        Outcome(result, "unavailable");
        Assert.Empty(await Ledger());
        Assert.Contains(result.Events, e => e.Contains("unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_review_pending_past_the_timeout_is_unavailable()
    {
        source.Review(world.Repo, world.Work!, new FindingsReport(1, [Finding()]), pollsUntilReady: 1000);
        var actions = new EngineActions(world.Providers, new ActionOptions(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(30))
        {
            ReviewTimeout = TimeSpan.FromSeconds(2),   // room for several reads on a loaded machine
        });
        var call = world.Call("findings.record", "external_review", 1, "{ source: one }");

        ActionResult result;
        var reads = 0;
        do
        {
            result = await actions.RunAsync(call, world.Scope, () => { }, Ct);
            await Task.Delay(20, Ct);
        }
        while (result.Kind == ActionResult.Wait && ++reads < 200);

        Outcome(result, "unavailable");
        Assert.True(reads > 1, "it waited before giving up");
        Assert.Equal(1, source.Requests);
        Assert.Empty(await Ledger());
    }

    // ---- findings.triage ----

    [Fact]
    public async Task A_triage_applies_each_state_with_its_actor_and_reason_and_the_namespace_follows()
    {
        await Reviewed("review.assess", Finding("a"), Finding("b", snippet: "void Add()"), Finding("c", snippet: "class Orders"));
        await Record();
        var ledger = await Ledger();
        string Id(string rule) => ledger.Single(f => f.Finding.Rule == rule).FindingId;
        Fixer();
        await Triaged("fix.triage",
            new TriageEntry(Id("a"), FindingStates.Fixed, "done"),
            new TriageEntry(Id("b"), FindingStates.Declined, "by design"),
            new TriageEntry(Id("c"), FindingStates.Escalated, "a product question"));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "applied");
        var after = await Ledger();
        Assert.Equal((FindingStates.Fixed, 1, world.Work), (after.Single(f => f.FindingId == Id("a")).State, after.Single(f => f.FindingId == Id("a")).Fixes,
            after.Single(f => f.FindingId == Id("a")).StateRevision));
        Assert.Equal(FindingStates.Declined, after.Single(f => f.FindingId == Id("b")).State);
        var triaged = (await History(after.Single(f => f.FindingId == Id("b")))).Last();
        Assert.Equal((FindingEventKinds.Triaged, FindingStates.Declined, "fix.triage", "by design", "fix.apply_triage"), (triaged.Kind, triaged.State, triaged.Actor, triaged.Reason, triaged.StepId));
        Assert.Equal((0L, 1L, 1L, 1L, 0L), (result.Findings!["open"], result.Findings["fixed"], result.Findings["declined"], result.Findings["escalated"], result.Findings["open_blocking"]));
    }

    [Theory]
    [InlineData("F-0000000000", "is not a finding in this run's ledger")]
    [InlineData("", "names no finding")]
    public async Task A_triage_naming_an_unknown_finding_is_invalid_and_applies_nothing(string unknown, string expected)
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var known = Assert.Single(await Ledger());
        await Triaged("fix.triage", new TriageEntry(known.FindingId, FindingStates.Fixed, "done"), new TriageEntry(unknown, FindingStates.Fixed, "done"));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "invalid");
        Assert.Contains(result.Events, e => e.Contains(expected, StringComparison.Ordinal));
        Assert.Equal(FindingStates.Open, Assert.Single(await Ledger()).State);
        Assert.Single(await History(known));
    }

    [Theory]
    [InlineData("done", "resolved", "state must be one of")]
    [InlineData(" ", "fixed", "a reason is required")]
    public async Task A_triage_entry_with_a_bad_state_or_no_reason_is_invalid(string reason, string state, string expected)
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Triaged("fix.triage", new TriageEntry(Assert.Single(await Ledger()).FindingId, state, reason));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "invalid");
        Assert.Contains(result.Events, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_retried_triage_applies_nothing_again_even_after_the_finding_moved_on()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var finding = Assert.Single(await Ledger());
        Fixer();
        await Triaged("verify_fix", new TriageEntry(finding.FindingId, FindingStates.Fixed, "verified"));
        var call = world.Call("findings.triage", "record_fixes", 1, "{ from: triage }");
        await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);
        // Before the retry, a person reopens the finding: the retry must not fix it again.
        await Triaged("a_person", new TriageEntry(finding.FindingId, FindingStates.Open, "not fixed after all"));
        Outcome(await Triage(stepId: "a_person.apply"), "applied");
        await Triaged("verify_fix", new TriageEntry(finding.FindingId, FindingStates.Fixed, "verified"));

        var retried = await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);

        Outcome(retried, "applied");
        var after = Assert.Single(await Ledger());
        Assert.Equal((FindingStates.Open, 1), (after.State, after.Fixes));
        Assert.Equal(3, (await History(finding)).Count);
    }

    [Fact]
    public async Task A_decline_is_posted_once_on_the_pull_request_and_not_when_post_declines_is_false()
    {
        await Reviewed("review.assess", Finding(), Finding("b", snippet: "void Add()"));
        await Record();
        // post_review: false, here and below: these count the declines alone; the review summary has its own tests (SourceControlActionTests).
        Outcome(await world.RunAsync("scm.pull_request", "{ title: T-1, post_review: false }"), "ready");
        var pr = ActionRunAccess.Pr(world.PullRequests.Single());
        var ledger = await Ledger();
        await Triaged("fix.triage", new TriageEntry(ledger[0].FindingId, FindingStates.Declined, "not a bug: x is never null here"));
        var call = world.Call("findings.triage", "fix.apply_triage", 1, "{ from: triage }");

        await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);
        await world.Actions.RunAsync(call, world.Scope, () => { }, Ct);
        await Triaged("fix.triage", new TriageEntry(ledger[1].FindingId, FindingStates.Declined, "quiet"));
        Outcome(await Triage(stepId: "fix.apply_quietly", postDeclines: false), "applied");

        var comment = Assert.Single(world.Forge.Comments(pr));
        Assert.Contains($"Finding {ledger[0].FindingId} declined", comment, StringComparison.Ordinal);
        Assert.Contains("not a bug: x is never null here", comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_decline_before_a_pull_request_is_open_is_noted_not_posted()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Triaged("fix.triage", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Declined, "by design"));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "applied");
        Assert.Contains(result.Events, e => e.Contains("not posted: no pull request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_decline_made_before_the_pull_request_opened_is_posted_when_it_opens_and_only_once()
    {
        // M6 follow-up 5 (LOG 164, 249): std's fix loop runs before merge_into_parent opens the pull request.
        await Reviewed("review.assess", Finding(), Finding("b", snippet: "void Add()"));
        await Record();
        var ledger = await Ledger();
        await Triaged("fix.triage", new TriageEntry(ledger[0].FindingId, FindingStates.Declined, "not a bug: x is never null here"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");

        var opened = await world.RunAsync("scm.pull_request", "{ title: T-1, post_review: false }", "deliver.open_pr");
        Outcome(opened, "ready");
        var pr = ActionRunAccess.Pr(world.PullRequests.Single());
        Assert.Contains(opened.Events, e => e.StartsWith($"the decline of {ledger[0].FindingId} is posted", StringComparison.Ordinal));
        // A decline after the pull request opened is posted by its triage; opening again (a re-entry) posts neither twice.
        await Triaged("fix.triage", new TriageEntry(ledger[1].FindingId, FindingStates.Declined, "by design"));
        Outcome(await Triage(stepId: "fix.apply_triage_2"), "applied");
        Outcome(await world.RunAsync("scm.pull_request", "{ title: T-1, post_review: false }", "deliver.open_pr"), "ready");

        var comments = world.Forge.Comments(pr);
        Assert.Equal(2, comments.Count);
        Assert.Contains(comments, c => c.Contains("not a bug: x is never null here", StringComparison.Ordinal));
        Assert.Contains(comments, c => c.Contains("by design", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pull_request_with_post_declines_false_posts_none()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Triaged("fix.triage", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Declined, "by design"));
        Outcome(await Triage(stepId: "fix.apply_triage", postDeclines: false), "applied");

        Outcome(await world.RunAsync("scm.pull_request", "{ title: T-1, post_declines: false, post_review: false }", "deliver.open_pr"), "ready");

        Assert.Empty(world.Forge.Comments(ActionRunAccess.Pr(world.PullRequests.Single())));
    }

    // Check 31 on reopen_on is the core's at step start (ShellToCoreTests; LOG 488).

    // ---- Review of PR 11 ----

    [Theory]
    [InlineData(FindingStates.Fixed, "[open, declined, escalated]", "invalid")]
    [InlineData(FindingStates.Declined, "[fixed, open]", "invalid")]
    [InlineData(FindingStates.Fixed, "[fixed, open]", "applied")]
    public async Task A_triage_may_set_only_the_states_its_step_allows(string state, string states, string expected)
    {
        await Reviewed("review.assess", Finding());
        await Record();
        Fixer();
        await Triaged("fix.triage", new TriageEntry(Assert.Single(await Ledger()).FindingId, state, "because"));

        var result = await Triage(stepId: "fix.apply_triage", states: states);

        Outcome(result, expected);
        Assert.Equal(expected == "applied" ? state : FindingStates.Open, Assert.Single(await Ledger()).State);
        if (expected == "invalid")
            Assert.Contains(result.Events, e => e.Contains("this step may set only", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(FindingStates.Declined, "applied", FindingStates.Declined)]
    [InlineData(FindingStates.Fixed, "invalid", FindingStates.Declined)]
    public async Task States_limit_changes_so_a_verifier_may_restate_a_declined_finding_but_not_fix_it(string state, string expected, string after)
    {
        // LOG 512 (diagnosis 3(d), 6.1): record_fixes' states [fixed, open] neither refuses a restatement nor overturns a decline.
        await Reviewed("review.assess", Finding());
        await Record();
        var id = Assert.Single(await Ledger()).FindingId;
        await Triaged("fix.triage", new TriageEntry(id, FindingStates.Declined, "by design"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");
        Fixer();
        await Triaged("fix.verify_fix", new TriageEntry(id, state, "as the ledger says"));

        var result = await Triage(stepId: "fix.record_fixes", states: "[fixed, open]");

        Outcome(result, expected);
        var finding = Assert.Single(await Ledger());
        Assert.Equal(after, finding.State);
        Assert.Equal(2, (await History(finding)).Count);
        if (expected == "applied")
            Assert.Contains(result.Events, e => e.EndsWith("1 entries, 0 state changes", StringComparison.Ordinal));
        else
            Assert.Contains(result.Events, e => e.Contains($"{id} is declined; this step may change only findings that are fixed, open", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restated_decline_of_a_blocking_finding_is_not_counted_so_it_does_not_go_to_a_person_again()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var id = Assert.Single(await Ledger()).FindingId;
        await Triaged("fix.triage", new TriageEntry(id, FindingStates.Declined, "by design"));
        Assert.Equal(1L, Output(await Triage(stepId: "fix.apply_triage"), "declined_blocking"));

        var restated = await Triage(stepId: "fix.apply_triage_2");

        Outcome(restated, "applied");
        Assert.Equal(0L, Output(restated, "declined_blocking"));
    }

    [Fact]
    public async Task A_triage_counts_its_escalations_and_its_declines_of_blocking_and_of_demonstrated_findings_itself()
    {
        await Reviewed("review.assess", Finding("blocking"), Finding("demonstrated", blocking: false, basis: FindingBases.Demonstrated, snippet: "void Add()"),
            Finding("both", basis: FindingBases.Demonstrated, snippet: "Add()"), Finding("minor", blocking: false, snippet: "class Orders"), Finding("ask", snippet: "x"));
        await Record();
        var ledger = await Ledger();
        string Id(string rule) => ledger.Single(f => f.Finding.Rule == rule).FindingId;
        await Triaged("fix.triage", new TriageEntry(Id("blocking"), FindingStates.Declined, "no"), new TriageEntry(Id("demonstrated"), FindingStates.Declined, "no"),
            new TriageEntry(Id("both"), FindingStates.Declined, "no"), new TriageEntry(Id("minor"), FindingStates.Declined, "no"),
            new TriageEntry(Id("ask"), FindingStates.Escalated, "a person decides"));

        var result = await Triage(stepId: "fix.apply_triage");

        // A blocking demonstrated decline counts in both declined outputs.
        Assert.Equal((1L, 2L, 2L), (Output(result, "escalated"), Output(result, "declined_blocking"), Output(result, "declined_demonstrated")));
    }

    [Theory]
    [InlineData("[escalated]", "applied")]
    [InlineData("[escalated, declined_blocking, declined_demonstrated]", "invalid")]
    [InlineData(null, "invalid")]
    [InlineData("~", "invalid")]   // refused at load (check 31); were it to reach the engine, it reads as unset, as the API does
    public async Task A_person_triage_must_decide_exactly_the_classes_its_step_names(string? personDecides, string expected)
    {
        // F13: the workflow, not the engine, says which findings a person must decide. A step naming only escalations lets a
        // declined blocking finding through; one naming all three, or none (the default), sends it back to the person.
        await Reviewed("review", Finding());
        Outcome(await Record(), "recorded");
        var id = Assert.Single(await Ledger()).FindingId;
        await Triaged("fix.triage", new TriageEntry(id, FindingStates.Declined, "agent"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");
        await Produced("fix.person_triage", "person_triage", ArtifactShapes.WriteLibrary(new Triage(1, [])));

        var result = await world.RunAsync("findings.triage",
            $"{{ from: person_triage, complete: true{(personDecides is null ? "" : ", person_decides: " + personDecides)} }}", "fix.apply_person_triage");

        Outcome(result, expected);
        if (expected == "invalid")
            Assert.Contains(result.Events, e => e.Contains($"{id} is declined blocking; this triage must decide it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_weaker_re_raise_does_not_downgrade_the_finding()
    {
        await Reviewed("review.assess", Finding(basis: FindingBases.Demonstrated) with { Proof = "OrdersTests.Add_null fails", Severity = "critical" });
        await Record();
        await Reviewed("review.assess", Finding(blocking: false) with { Severity = "low", Description = "Reworded" });

        var again = await Record();

        var finding = Assert.Single(await Ledger()).Finding;
        Assert.Equal((true, FindingBases.Demonstrated, "critical", "OrdersTests.Add_null fails", "Reworded"),
            (finding.Blocking, finding.Basis, finding.Severity, finding.Proof, finding.Description));
        Assert.Equal(1, again.Findings!["open_blocking"]);
    }

    [Fact]
    public async Task Each_findings_action_returns_a_higher_ledger_version()
    {
        await Reviewed("review.assess", Finding());
        var first = await Record();
        var second = await Record();
        await Triaged("fix.triage", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Declined, "no"));
        var third = await Triage(stepId: "fix.apply_triage");

        Assert.True(first.FindingsVersion > 0 && second.FindingsVersion > first.FindingsVersion && third.FindingsVersion > second.FindingsVersion,
            $"{first.FindingsVersion}, {second.FindingsVersion}, {third.FindingsVersion}");
        Assert.Equal(third.FindingsVersion, third.ToOutcome().FindingsVersion);
    }

    [Fact]
    public async Task Parallel_recorders_each_return_the_counts_of_the_ledger_at_their_version()
    {
        const int reviewers = 8;
        for (var i = 0; i < reviewers; i++)
            await Produced($"review_{i}", $"report_{i}", ArtifactShapes.WriteLibrary(new FindingsReport(1, [Finding($"rule-{i}", snippet: $"line {i}")])));
        // Calls are made up front: the world's own bookkeeping is not for several threads.
        var calls = Enumerable.Range(0, reviewers).Select(i => world.Call("findings.record", $"review_{i}.record", 1, $"{{ source: report_{i} }}")).ToList();
        var scope = world.Scope;

        var results = await Task.WhenAll(calls.Select(c => Task.Run(() => world.Actions.RunAsync(c, scope, () => { }, Ct), Ct)));

        // Each recorder raised one finding with one event, so the counts belong to the version when the two are equal; the
        // workflow keeps the highest version's (FindingsNamespaceTests), which holds every recorder's finding.
        Assert.All(results, r => Assert.Equal(r.FindingsVersion, r.Findings!["open"]));
        Assert.Equal(reviewers, results.MaxBy(r => r.FindingsVersion)!.Findings!["open"]);
    }

    /// <summary>The queries each step makes, over a ledger of <paramref name="count"/> findings that every step reads or changes.</summary>
    static async Task<IReadOnlyList<(string Step, int Queries)>> QueriesWith(int count)
    {
        await using var t = new FindingsActionTests();
        var made = new List<(string, int)>();
        async Task Step(string name, string outcome, Func<Task<ActionResult>> run)
        {
            var before = t.records.Queries;
            Outcome(await run(), outcome);
            made.Add((name, t.records.Queries - before));
        }

        await t.Reviewed("review", [.. Enumerable.Range(0, count).Select(i => Finding($"rule-{i}", snippet: $"line {i}"))]);
        await Step("raise", "recorded", () => t.Record());
        await Step("re-raise", "recorded", () => t.Record());
        await t.Triaged("fix.triage", [.. (await t.Ledger()).Select(f => new TriageEntry(f.FindingId, FindingStates.Declined, "by design"))]);
        await Step("triage", "applied", () => t.Triage());
        await t.PersonTriaged("fix.person_triage");
        await Step("incomplete person's triage", "invalid", () => t.world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage"));
        await Step("post the declines", "ready", () => t.world.RunAsync("scm.pull_request", "{ title: T-1 }", "deliver.open_pr"));
        Assert.Equal(count, t.world.Forge.Comments(ActionRunAccess.Pr(t.world.PullRequests.Single())).Count(c => c.Contains("by design", StringComparison.Ordinal)));
        return made;
    }

    [Fact]
    public async Task The_number_of_queries_does_not_grow_with_the_number_of_findings() => Assert.Equal(await QueriesWith(1), await QueriesWith(7));

    [Fact]
    public async Task Two_problems_of_one_rule_in_one_file_with_no_symbol_or_snippet_stay_two_and_a_true_duplicate_is_noted()
    {
        ReportedFinding Bare(string title) => Finding() with { Title = title, Location = new FindingLocation("acme/api", File) };
        await Reviewed("review.assess", Bare("x may be null"), Bare("y may be null"), Bare("x may be null"));

        var result = await Record();

        Assert.Equal(2L, Output(result, "new"));
        Assert.Equal(2, (await Ledger()).Count);
        Assert.Contains(result.Events, e => e.Contains("\"x may be null\"", StringComparison.Ordinal) && e.Contains("recorded once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fix_moves_the_state_revision_so_only_a_later_change_reopens_it()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var raisedAt = world.Work;
        var fixedAt = world.CommitWork(File, "class Orders { void Add() { if (x) { } } } // fixed\n");
        await Triaged("verify_fix", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Fixed, "verified"));
        Outcome(await Triage(stepId: "fix.record_fixes", states: "[fixed, open]"), "applied");
        Assert.Equal((fixedAt, raisedAt), (Assert.Single(await Ledger()).StateRevision, (await Ledger())[0].RaisedRevision));

        await Reviewed("review.assess", Finding());
        Assert.Equal(0L, Output(await Record(), "reopened"));
        Assert.Equal(FindingStates.Fixed, Assert.Single(await Ledger()).State);

        world.CommitWork(File, "class Orders { void Add() { if (x) { } } } // changed again\n");
        await Reviewed("review.assess", Finding());
        Assert.Equal(1L, Output(await Record(), "reopened"));
        Assert.Equal(FindingStates.Open, Assert.Single(await Ledger()).State);
    }

    [Fact]
    public async Task A_triage_naming_a_finding_twice_is_invalid()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var id = Assert.Single(await Ledger()).FindingId;
        await Triaged("fix.triage", new TriageEntry(id, FindingStates.Declined, "no"), new TriageEntry(id, FindingStates.Open, "yes"));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "invalid");
        Assert.Contains(result.Events, e => e.Contains("named more than once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_triage_of_another_schema_is_invalid()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Produced("fix.triage", "triage", ArtifactShapes.WriteLibrary(new Triage(2, [new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Open, "x")])));

        var result = await Triage(stepId: "fix.apply_triage");

        Outcome(result, "invalid");
        Assert.Contains(result.Events, e => e.Contains("schema must be 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_finding_raised_in_both_this_run_and_a_child_is_re_raised_in_this_runs_ledger()
    {
        var child = world.RunId + ".a.1";
        var at = DateTimeOffset.UtcNow;
        (await world.Records.AppendAsync(new RecordBatch(Runs: [new RunRecord(child, world.RunId, "ticket_delivery", "completed", "me", ["acme/api"], false, at, null)]), Ct)).Unwrap();
        var fingerprint = Fingerprints.Of(Finding());
        (await world.Records.AppendAsync(new RecordBatch(Findings:
        [
            new FindingRecord(child, Fingerprints.LedgerId(child, fingerprint), fingerprint, Finding(), "child", null, FindingStates.Open, world.Work, world.Work, 0, 0, 0, false, at),
            new FindingRecord(world.RunId, Fingerprints.LedgerId(world.RunId, fingerprint), fingerprint, Finding(), "own", null, FindingStates.Open, world.Work, world.Work, 0, 0, 0, false, at),
        ]), Ct)).Unwrap();
        await Reviewed("review.assess", Finding());

        await Record();

        var ledger = await Ledger();
        Assert.Equal((0, 1), (ledger.Single(f => f.RunId == child).Reraises, ledger.Single(f => f.RunId == world.RunId).Reraises));
    }

    [Fact]
    public async Task A_triage_repeating_a_findings_state_changes_nothing()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var id = Assert.Single(await Ledger()).FindingId;
        Fixer();
        await Triaged("verify_fix", new TriageEntry(id, FindingStates.Fixed, "verified"));
        Outcome(await Triage(stepId: "fix.record_fixes"), "applied");
        var once = Assert.Single(await Ledger());
        world.CommitWork("src/Other.cs", "class Other { int z; }\n");

        Outcome(await Triage(stepId: "fix.record_fixes"), "applied");

        var twice = Assert.Single(await Ledger());
        Assert.Equal((1, once.StateRevision), (twice.Fixes, twice.StateRevision));
    }

    // ---- Re-check of PR 11 ----

    [Fact]
    public async Task A_finding_cannot_be_fixed_with_nothing_committed_since_it_was_raised()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        var id = Assert.Single(await Ledger()).FindingId;
        await Triaged("verify_fix", new TriageEntry(id, FindingStates.Fixed, "verified"));

        var noFix = await Triage(stepId: "fix.record_fixes", states: "[fixed, open]");
        Fixer();
        var afterAFix = await Triage(stepId: "fix.record_fixes", states: "[fixed, open]");

        Outcome(noFix, "invalid");
        Assert.Contains(noFix.Events, e => e.Contains("nothing has been committed", StringComparison.Ordinal));
        Outcome(afterAFix, "applied");
        Assert.Equal(FindingStates.Fixed, Assert.Single(await Ledger()).State);
    }

    [Fact]
    public async Task A_reopened_finding_needs_a_commit_after_its_reopening_to_be_fixed_again()
    {
        await Reviewed("review.assess", Finding());
        await Record();
        await Fix(Assert.Single(await Ledger()), "verify");
        world.CommitWork(File, "class Orders { void Add() { if (x) { } } } // changed\n");
        await Reviewed("review.assess", Finding());
        Assert.Equal(1L, Output(await Record(), "reopened"));
        await Triaged("verify_fix", new TriageEntry(Assert.Single(await Ledger()).FindingId, FindingStates.Fixed, "verified"));

        Outcome(await Triage(stepId: "fix.record_fixes"), "invalid");
    }

    // ---- Integration (LOG 190) ----

    [Theory]
    [InlineData("api")]
    [InlineData("Acme/API")]
    public async Task A_finding_naming_the_runs_repository_by_short_name_or_case_is_recorded_in_it_and_raised_at_its_head(string written)
    {
        await Reviewed("review.assess", Finding() with { Location = Finding().Location with { Repository = written } });

        Outcome(await Record(), "recorded");

        var finding = Assert.Single(await Ledger());
        Assert.Equal(("acme/api", world.Work), (finding.Finding.Location.Repository, finding.RaisedRevision));
        await Reviewed("review.assess", Finding());
        Assert.Equal(1L, Output(await Record(), "reraised"));
    }

    /// <summary>LOG 190 and 198 (review F4 of PR 14): one rule for findings and child runs; a name several repositories end with is kept.</summary>
    [Theory]
    [InlineData("api", "acme/api,acme/web", "acme/api")]
    [InlineData("ACME/Web", "acme/api,acme/web", "acme/web")]
    [InlineData("api", "acme/api,other/api", "api")]
    [InlineData("client", "acme/api", "client")]
    public void A_repository_is_named_as_the_run_names_it_only_when_exactly_one_matches(string written, string known, string expected) =>
        Assert.Equal(expected, RepositoryNames.As(written, known.Split(',')));

    [Fact]
    public async Task A_finding_in_a_repository_the_run_has_not_prepared_cannot_be_fixed_by_a_triage()
    {
        await Reviewed("review.assess", Finding() with { Location = Finding().Location with { Repository = "acme/elsewhere" } });
        await Record();
        var finding = Assert.Single(await Ledger());
        Assert.Null(finding.RaisedRevision);
        Fixer();
        await Triaged("verify_fix", new TriageEntry(finding.FindingId, FindingStates.Fixed, "verified"));

        var result = await Triage(stepId: "fix.record_fixes", states: "[fixed, open]");

        Outcome(result, "invalid");
        Assert.Contains(result.Events, e => e.Contains("which this run has not prepared", StringComparison.Ordinal));
        Assert.Equal(FindingStates.Open, Assert.Single(await Ledger()).State);
    }

    // Check 31 on states (empty, or not finding states) is the core's at step start (ShellToCoreTests; LOG 488).

    // ---- a person's triage through a decision (LOG 248; F8) ----

    /// <summary>
    /// A person's answer that gave the artifact <paramref name="name"/>: the workflow's scope names them on it, and the API's
    /// record of the answer makes them one of the run's people.
    /// </summary>
    async Task Answered(string actor, string name = "person_triage")
    {
        var at = world.Artifacts.FindIndex(a => a.Name == name);
        var given = world.Artifacts[at] = world.Artifacts[at] with { AnsweredBy = actor };
        var args = new FeatureFlow.Interpreter.Wire.AnswerArgs("w-1", actor, "triaged", Artifacts: new Dictionary<string, string> { [name] = given.Ref });
        var text = System.Text.Json.JsonSerializer.Serialize(args, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        (await world.Records.AppendAsync(new RecordBatch(Answers: [new AnswerRecord(world.RunId, "w-1", actor, text, "recorded", DateTimeOffset.UtcNow, State: DeliveryStates.Delivered)]), Ct)).Unwrap();
    }

    async Task PersonTriaged(string stepId, params TriageEntry[] entries) => await Produced(stepId, "person_triage", ArtifactShapes.WriteLibrary(new Triage(1, entries)));

    [Fact]
    public async Task A_person_s_triage_through_a_decision_is_recorded_as_the_authenticated_person()
    {
        await Reviewed("review", Finding(basis: FindingBases.Demonstrated));
        Outcome(await Record(), "recorded");
        var finding = Assert.Single(await Ledger());
        await PersonTriaged("fix.person_triage", new TriageEntry(finding.FindingId, FindingStates.Declined, "a known limitation, accepted"));
        await Answered("alice");

        var result = await Triage(from: "person_triage", stepId: "fix.apply_person_triage");

        Outcome(result, "applied");
        Assert.Equal(1, Output(result, "declined_blocking"));
        Assert.Equal(FindingStates.Declined, Assert.Single(await Ledger()).State);
        var triaged = (await History(finding)).Last();
        Assert.Equal((FindingEventKinds.Triaged, FindingStates.Declined, "alice"), (triaged.Kind, triaged.State, triaged.Actor));
        Assert.Contains(result.Events, e => e.Contains("by alice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_triage_no_person_gave_is_recorded_as_its_step_though_a_person_answered_with_the_same_content()
    {
        // Which artifact an answer gave is the workflow's to say (SessionAnswerTests); equal content does not take a person's name.
        await Reviewed("review", Finding());
        Outcome(await Record(), "recorded");
        var finding = Assert.Single(await Ledger());
        var entry = new TriageEntry(finding.FindingId, FindingStates.Declined, "not a bug");
        await PersonTriaged("fix.person_triage", entry);
        await Answered("alice");
        await Triaged("fix.triage", entry);

        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");

        Assert.Equal("fix.triage", (await History(finding)).Last().Actor);
    }

    [Theory]
    [InlineData(FindingStates.Escalated, false)]
    [InlineData(FindingStates.Declined, true)]
    public async Task A_complete_triage_that_leaves_out_what_the_agent_could_not_clear_is_invalid(string agentState, bool demonstrated)
    {
        // Review F1: a person's triage (complete: true) must decide every escalated finding, and every declined blocking or
        // demonstrated one; leaving one out, even with an empty triage, applies nothing and goes back to the person.
        await Reviewed("review", Finding(basis: demonstrated ? FindingBases.Demonstrated : FindingBases.Reasoned), Finding("b", snippet: "void Add()"));
        Outcome(await Record(), "recorded");
        var ledger = await Ledger();
        await Triaged("fix.triage", new TriageEntry(ledger[0].FindingId, agentState, "agent"), new TriageEntry(ledger[1].FindingId, FindingStates.Escalated, "agent"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");

        await PersonTriaged("fix.person_triage", new TriageEntry(ledger[1].FindingId, FindingStates.Open, "fix it"));
        var partial = await world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage");
        Outcome(partial, "invalid");
        Assert.Contains(partial.Events, e => e.Contains($"{ledger[0].FindingId} is {agentState}", StringComparison.Ordinal));
        await Produced("fix.person_triage", "person_triage", ArtifactShapes.WriteLibrary(new Triage(1, [])));
        Outcome(await world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage_2"), "invalid");

        await PersonTriaged("fix.person_triage", new TriageEntry(ledger[0].FindingId, FindingStates.Open, "fix it"), new TriageEntry(ledger[1].FindingId, FindingStates.Open, "fix it"));
        Outcome(await world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage_3"), "applied");
        Assert.All(await Ledger(), f => Assert.Equal(FindingStates.Open, f.State));
    }

    [Fact]
    public async Task A_complete_triage_need_not_decide_again_what_a_person_already_decided()
    {
        // LOG 512 (diagnosis 6.2): a later pass asks the person only about what an agent declined or escalated since.
        await Reviewed("review", Finding(), Finding("b", snippet: "void Add()"));
        Outcome(await Record(), "recorded");
        var ledger = await Ledger();
        var (first, second) = (ledger[0].FindingId, ledger[1].FindingId);
        await Triaged("fix.triage", new TriageEntry(first, FindingStates.Declined, "agent"));
        Outcome(await Triage(stepId: "fix.apply_triage"), "applied");
        await PersonTriaged("fix.person_triage", new TriageEntry(first, FindingStates.Declined, "accepted"));
        await Answered("alice");
        Outcome(await world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage"), "applied");
        // The next pass: an agent restates the person's decline and declines another blocking finding.
        await Triaged("fix.triage", new TriageEntry(first, FindingStates.Declined, "as before"), new TriageEntry(second, FindingStates.Declined, "agent"));
        Assert.Equal(1L, Output(await Triage(stepId: "fix.apply_triage_2"), "declined_blocking"));

        await PersonTriaged("fix.person_triage", new TriageEntry(second, FindingStates.Declined, "accepted too"));
        await Answered("alice");
        var result = await world.RunAsync("findings.triage", "{ from: person_triage, complete: true }", "fix.apply_person_triage_2");

        Outcome(result, "applied");
        Assert.All(await Ledger(), f => Assert.Equal(FindingStates.Declined, f.State));
    }

    // ---- person_decides in the plan ----

    static (Interpreter.RunCore? Core, IReadOnlyList<Diagnostic> Diagnostics) Started(string applyWith)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "person-classes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "templates"));
        System.IO.File.WriteAllText(Path.Combine(root, "library.yaml"), "name: pc\nversion: 0.1.0\ndependencies:\n  - { name: std }\n");
        System.IO.File.WriteAllText(Path.Combine(root, "templates", "triage.yaml"), $$"""
            api_version: feature-flow/v1
            kind: template
            metadata: { name: triage, level: ticket }
            parameters:
              classes: { type: array, default: [escalated] }
            artifact_types: [std:artifact_types/triage]
            defaults:
              routes:
                by_class: { failure: { escalate: true }, blocked: { escalate: true } }
            steps:
              - id: person_triage
                decision: { type: findings.triage, prompt: std:prompts/findings_triage }
                produces:
                  triaged: [{ name: person_triage, type: std:artifact_types/triage }]
                outcomes: { triaged: success }
              - id: apply
                action: findings.triage
                with: {{applyWith}}
                consumes: [{ name: person_triage }]
                routes:
                  applied: { end: completed }
                  invalid: person_triage
            """);
        var d = new DiagnosticBag();
        var libraries = new Library.LibrarySet(Library.Library.Open(Path.Combine(Repository.Root, "library", "std"), d)!, Library.Library.Open(root, d)!);
        return Interpreter.RunCore.Start(libraries, new LibraryReference("pc", "templates", "triage"), new Interpreter.RunInfo("run-1", ["acme/api"], new Dictionary<string, YNode>()));
    }

    [Theory]
    [InlineData("{ from: person_triage, complete: true, person_decides: [escalated] }", "escalated")]
    [InlineData("{ from: person_triage, complete: true, person_decides: [declined_demonstrated, escalated] }", "declined_demonstrated escalated")]
    [InlineData("{ from: person_triage, complete: true }", "declined_blocking declined_demonstrated escalated")]
    [InlineData("{ from: person_triage, person_decides: [escalated] }", "declined_blocking declined_demonstrated escalated")]
    [InlineData("{ from: person_triage, complete: false, person_decides: [escalated] }", "declined_blocking declined_demonstrated escalated")]
    public void The_plan_says_which_classes_a_person_decides(string applyWith, string expected)
    {
        // A step that is not complete decides nothing for a person, so with none the classes are the default (docs/04 s11.2).
        var (core, diagnostics) = Started(applyWith);
        Assert.True(core is not null, string.Join("; ", diagnostics.Select(x => x.Message)));

        Assert.Equal(expected, string.Join(" ", FindingsLedger.PersonClasses(core.Plan).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("{ from: person_triage, complete: true, person_decides: { expr: \"params.classes\" } }", "findings.triage input 'person_decides' must be written as a literal")]
    [InlineData("{ from: person_triage, complete: true, person_decides: [escalated, open] }", "findings.triage input 'person_decides' must name one or more of escalated, declined_blocking, declined_demonstrated")]
    [InlineData("{ from: person_triage, complete: true, person_decides: ~ }", "findings.triage input 'person_decides' must be written as a literal value, not null")]
    [InlineData("{ from: person_triage, complete: true, person_decides: [] }", "findings.triage input 'person_decides' must not be empty")]
    [InlineData("{ from: person_triage, complete: ~, person_decides: [escalated] }", "findings.triage input 'complete' must be written as a literal value, not null")]
    [InlineData("{ from: person_triage, complete: { expr: \"true\" }, person_decides: [escalated] }", "findings.triage input 'complete' must be written as a literal")]
    public void Person_decides_is_a_literal_list_of_the_classes(string applyWith, string expected)
    {
        var (core, diagnostics) = Started(applyWith);

        Assert.Null(core);
        Assert.Contains(diagnostics, x => x.Check == Checks.StepInputs && x.Message.Contains(expected, StringComparison.Ordinal));
    }
}
