using System.Text;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Validation;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The run the core's classes work on: its plan as it is now, its state, options and libraries, the commands the shell has not
/// taken yet, and the notes on its timeline. It decides nothing.
/// </summary>
internal sealed class RunData(RunInfo info, RunOptions options, LibrarySet? libraries, LibraryReference? template, IFindingsSource? findings)
{
    Dictionary<string, Step> byId = [];

    public Plan Plan { get; private set; } = null!;
    public RunInfo Info => info;
    public RunOptions Options => options;
    public RunState State { get; } = new();

    /// <summary>The library set steps resolve now; a mid-run library override replaces it. Null for a run started from a plan.</summary>
    public LibrarySet? Libraries { get; set; } = libraries;

    /// <summary>The template the plan is loaded from again for each patch. Null for a run started from a plan.</summary>
    public LibraryReference? Template => template;

    /// <summary>What the shell must do, not yet taken.</summary>
    public List<Command> Outbox { get; } = [];

    public static Plan? Load(LibrarySet libraries, LibraryReference template, RunInfo run, IReadOnlyList<PatchDocument> patches, DiagnosticBag diagnostics)
    {
        var plan = PlanLoader.LoadTemplate(libraries, template, diagnostics, new LoadOptions(run.Parameters, run.Repositories, patches));
        if (plan is not null)
            PlanValidator.Validate(plan, libraries, diagnostics);
        return plan;
    }

    public void SetPlan(Plan plan)
    {
        Plan = plan;
        byId = [];
        foreach (var step in plan.AllSteps)
            byId.TryAdd(step.Id, step);
    }

    public Step? StepById(string id) => byId.GetValueOrDefault(id);

    /// <summary>A full step id or a fragment use id in the current plan, as the step a run continues at.</summary>
    public string? FindIn(string id) => FindIn(Plan, byId, id);

    public static string? FindIn(Plan plan, IReadOnlyDictionary<string, Step> steps, string id) =>
        steps.ContainsKey(id) ? id : plan.Instances.FirstOrDefault(i => i.Id == id)?.FirstStepId;

    /// <summary>The position, in the container's branch list, of the branch a step belongs to.</summary>
    public int? BranchOf(Step step, string containerId)
    {
        for (var lane = step.Lane; lane.Length > 0;)
        {
            var hash = lane.LastIndexOf('#');
            var owner = lane[..hash];
            if (owner == containerId)
            {
                var number = int.Parse(lane[(hash + 1)..], System.Globalization.CultureInfo.InvariantCulture);
                return StepById(containerId)!.Container!.Branches.FindIndex(b => b.Index == number);
            }

            lane = StepById(owner)?.Lane ?? "";
        }

        return null;
    }

    public bool InContainer(string stepId, string containerId) => StepById(stepId) is { } step && BranchOf(step, containerId) is not null;

    public StepRecord Record(string stepId)
    {
        if (!State.Steps.TryGetValue(stepId, out var record))
            State.Steps[stepId] = record = new StepRecord();
        return record;
    }

    /// <summary>Executions a step has started: <c>steps.&lt;id&gt;.executions</c>.</summary>
    public int Executions(string stepId) => State.Steps.GetValueOrDefault(stepId)?.Executions ?? 0;

    /// <summary>The <c>run.child</c> step that started a running child, or null when no running child has that workflow id.</summary>
    public string? ChildStep(string workflowId) => State.Children.LastOrDefault(c => c.WorkflowId == workflowId)?.StepId;

    /// <summary>The identity of a step's execution, by which its activity is idempotent and its agent's questions are held.</summary>
    public string StepKey(string stepId, int execution) => $"{Info.Id}/{stepId}/{execution}";

    /// <summary>The attempt allowance: the step's limit, else its own document's <c>defaults.limits</c>, else the engine default (LOG 77).</summary>
    public long Allowance(Step step) =>
        step.Limits?.Attempts ?? step.Scope.DocumentScope.Document.Defaults.Limits?.Attempts ?? Options.DefaultAttempts;

    public void Trace(string kind, string stepId, string? detail = null) => Trace(new TraceEntry(kind, stepId, detail));

    public void Trace(TraceEntry entry) => State.Trace.Add(entry);

    /// <summary>An entry that begins an execution of a step: <c>started</c> or <c>resumed</c>.</summary>
    public void TraceExecution(string kind, string stepId, int execution) => Trace(new TraceEntry(kind, stepId, $"execution {execution}") { Execution = execution });

    /// <summary>Who did something and why: <c>by &lt;actor&gt;</c>, with <c>: &lt;reason&gt;</c> only when the person gave one (LOG 502).</summary>
    public static string By(string actor, string? reason) => string.IsNullOrWhiteSpace(reason) ? $"by {actor}" : $"by {actor}: {reason}";

    public void AddContext(string kind, string stepId, int execution, string text) => AddContext(new ContextEntry(kind, stepId, execution, text));

    public void AddContext(ContextEntry entry)
    {
        State.Context.Add(entry with { Text = RunContexts.Bounded(entry.Text, RunContexts.MaxEntryBytes - Encoding.UTF8.GetByteCount(entry.Lead)) });
        if (State.Context.Count > RunContexts.MaxEntries)
            State.Context.RemoveRange(0, State.Context.Count - RunContexts.MaxEntries);
    }

    /// <summary>A count in the <c>findings</c> namespace now: from the source the core was given, else <see cref="RunState.Findings"/>.</summary>
    public long ReadFindings(string name) => findings?.Read(name) ?? State.Findings.GetValueOrDefault(name);
}
