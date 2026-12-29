using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;
using Step = FeatureFlow.Model.Plans.Step;

namespace FeatureFlow.Api;

/// <summary>
/// What showing the findings of <paramref name="ledger"/> needs beyond them: a finding's history, from the ledger; and, each
/// read once, the people of its run (the actors of the run's answers) and its run's plan, for the step that raised it.
/// </summary>
sealed class FindingReads(ApiServices services, RunAccess access, PlanReading reading, LedgerRecord ledger, CancellationToken ct)
{
    readonly Dictionary<string, IReadOnlySet<string>> people = new(StringComparer.Ordinal);
    readonly Dictionary<string, Plan?> plans = new(StringComparer.Ordinal);

    readonly ILookup<(string Run, string Finding), FindingEventRecord> histories = ledger.Events.ToLookup(e => (e.RunId, e.FindingId));

    /// <summary>The finding's events, oldest first.</summary>
    public IEnumerable<FindingEventRecord> HistoryOf(FindingRecord f) => histories[(f.RunId, f.FindingId)];

    /// <summary>Takes a run's plan and answers the caller has already read, so the views do not read them again.</summary>
    public void Know(string runId, Plan? plan, IReadOnlyList<AnswerRecord> answers)
    {
        plans[runId] = plan;
        people[runId] = PeopleOf(answers);
    }

    public async Task<IReadOnlySet<string>> PeopleAsync(string runId)
    {
        if (!people.TryGetValue(runId, out var found))
            people[runId] = found = PeopleOf((await services.Records.QueryAsync<AnswerRecord>(Queries.Answers,
                new Dictionary<string, string> { ["run_id"] = runId }, ct)).Unwrap());
        return found;
    }

    async Task<Plan?> PlanAsync(string runId)
    {
        if (!plans.TryGetValue(runId, out var plan))
            plans[runId] = plan = await access.RunAsync(runId, ct) is { } run ? (await reading.LoadPlanAsync(run, null, null, ct)).Plan?.Plan : null;
        return plan;
    }

    public async Task<FindingView> ViewAsync(FindingRecord f)
    {
        var decidedBy = FindingsLedger.PersonDecision(HistoryOf(f), await PeopleAsync(f.RunId));
        var plan = await PlanAsync(f.RunId);
        var (canMarkFixed, refusal) = MarkFixedOf(f);
        return FindingOf(f) with
        {
            RunId = f.RunId,
            NeedsPerson = FindingsLedger.AgentMayNotClear(f, PersonClassesOf(plan)) && decidedBy is null,
            DecidedByPerson = decidedBy,
            RaisedBy = RaisedByOf(f, plan),
            CanMarkFixed = canMarkFixed,
            MarkFixedRefusal = refusal,
            Reraises = f.Reraises,
            Fixes = f.Fixes,
            UpdatedAt = f.UpdatedAt,
        };
    }

    /// <summary>The findings of the run and its descendants with every finding's history, in one query.</summary>
    public static async Task<LedgerRecord> LedgerAsync(ApiServices services, string runId, CancellationToken ct) =>
        (await services.Records.QueryAsync<LedgerRecord>(Queries.Ledger, new Dictionary<string, string> { ["run_id"] = runId }, ct)).Unwrap().Single();

    /// <summary>A ledger entry as the API shows it: the finding as last raised, with its ledger id and state.</summary>
    static FindingView FindingOf(FindingRecord f)
    {
        var (finding, location) = (f.Finding, f.Finding.Location);
        return new FindingView(f.FindingId, f.State, finding.Rule, finding.Title, finding.Description, finding.Severity, finding.Blocking, finding.Basis,
            new FindingLocationView(location.Repository, location.File, location.Symbol, location.Snippet, location.Criterion),
            finding.RequiredCorrection, finding.Proof);
    }

    /// <summary>The people of a run: every actor its answers name, as the API authenticated them.</summary>
    public static IReadOnlySet<string> PeopleOf(IEnumerable<AnswerRecord> answers) =>
        answers.Select(a => RecordViews.ArgsOf(a.Answer)?.Actor).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The classes a person decides in a run (<see cref="FindingsLedger.PersonClasses"/>), from its plan; the default
    /// classes for a run with no plan to show.
    /// </summary>
    public static IReadOnlySet<string> PersonClassesOf(Plan? plan) => plan is null ? FindingClasses.Default : FindingsLedger.PersonClasses(plan);

    /// <summary>
    /// Who raised a finding: the step of the run's plan its source names, with the review angle where the step is a
    /// <c>for_each</c> branch over angles, and the step's form as the source (<c>agent</c>, <c>person</c> for a decision,
    /// <c>check</c> for an action); <c>external</c> for a findings source provider; the source as recorded when the plan
    /// cannot be read.
    /// </summary>
    static FindingRaisedView RaisedByOf(FindingRecord f, Plan? plan)
    {
        if (plan is null)
            return new FindingRaisedView(f.Source, null, "step", f.Model);
        if (plan.StepById(f.Source) is not { } step)
            return new FindingRaisedView(null, null, "external", f.Model);
        var form = ReadableForm.Form(step) switch { "agent" => "agent", "decision" => "person", _ => "check" };
        return new FindingRaisedView(step.Id, AngleOf(step), form, f.Model);
    }

    /// <summary>The item of the innermost <c>for_each</c> branch the step is in, within its own document, where it is text known at load.</summary>
    public static string? AngleOf(Step step)
    {
        for (var scope = step.Scope; scope is { Kind: ScopeKind.Branch }; scope = scope.Parent)
            if (scope is { IsForEach: true })
                return scope.Item is YScalar { IsNull: false } item ? item.Text : null;
        return null;
    }

    /// <summary>
    /// Whether a person may mark the finding fixed, and why not: the API does not read the work branch, so a finding is
    /// taken as fixable when its state last changed at another revision than the one it was raised at. The engine still
    /// refuses a <c>fixed</c> with nothing committed.
    /// </summary>
    static (bool CanMarkFixed, string? Refusal) MarkFixedOf(FindingRecord f) => f switch
    {
        { State: FindingStates.Fixed } => (false, "it is fixed already"),
        { RaisedRevision: null } =>
            (false, $"it was raised in {f.Finding.Location.Repository}, which this run has not prepared, so no commit of this run can fix it"),
        _ when f.StateRevision != f.RaisedRevision => (true, null),
        _ => (false, "nothing has been committed since it was raised, as far as the run recorded"),
    };
}
