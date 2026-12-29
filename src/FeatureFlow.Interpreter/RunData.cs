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
public sealed partial class RunCore
{
    internal static Plan? Load(LibrarySet libraries, LibraryReference template, RunInfo run, IReadOnlyList<PatchDocument> patches, DiagnosticBag diagnostics)
    {
        var plan = PlanLoader.LoadTemplate(libraries, template, diagnostics, new LoadOptions(run.Parameters, run.Repositories, patches));
        if (plan is not null)
            PlanValidator.Validate(plan, libraries, diagnostics);
        return plan;
    }

    void SetPlan(Plan plan)
    {
        Plan = plan;
        byId = [];
        foreach (var step in plan.AllSteps)
            byId.TryAdd(step.Id, step);
    }

    public Step? StepById(string id) => byId.GetValueOrDefault(id);

    /// <summary>A full step id or a fragment use id in the current plan, as the step a run continues at.</summary>
    string? FindIn(string id) => FindIn(Plan, byId, id);

    static string? FindIn(Plan plan, IReadOnlyDictionary<string, Step> steps, string id) =>
        steps.ContainsKey(id) ? id : plan.Instances.FirstOrDefault(i => i.Id == id)?.FirstStepId;

    /// <summary>The position, in the container's branch list, of the branch a step belongs to.</summary>
    int? BranchOf(Step step, string containerId)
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

    bool InContainer(string stepId, string containerId) => StepById(stepId) is { } step && BranchOf(step, containerId) is not null;

    StepRecord Record(string stepId)
    {
        if (!State.Steps.TryGetValue(stepId, out var record))
            State.Steps[stepId] = record = new StepRecord();
        return record;
    }

    /// <summary>Executions a step has started: <c>steps.&lt;id&gt;.executions</c>.</summary>
    public int Executions(string stepId) => State.Steps.GetValueOrDefault(stepId)?.Executions ?? 0;

    /// <summary>The identity of a step's execution, by which its activity is idempotent and its agent's questions are held.</summary>
    public string StepKey(string stepId, int execution) => $"{Run.Id}/{stepId}/{execution}";

    /// <summary>The attempt allowance: the step's limit, else its own document's <c>defaults.limits</c>, else the engine default (LOG 77).</summary>
    public long Allowance(Step step) =>
        step.Limits?.Attempts ?? step.Scope.DocumentScope.Document.Defaults.Limits?.Attempts ?? Options.DefaultAttempts;

    void Trace(string kind, string stepId, string? detail = null) => Trace(new TraceEntry(kind, stepId, detail));

    void Trace(TraceEntry entry) => State.Trace.Add(entry);

    /// <summary>An entry that begins an execution of a step: <c>started</c> or <c>resumed</c>.</summary>
    void TraceExecution(string kind, string stepId, int execution) => Trace(new TraceEntry(kind, stepId, $"execution {execution}") { Execution = execution });

    /// <summary>Who did something and why: <c>by &lt;actor&gt;</c>, with <c>: &lt;reason&gt;</c> only when the person gave one (LOG 502).</summary>
    static string By(string actor, string? reason) => string.IsNullOrWhiteSpace(reason) ? $"by {actor}" : $"by {actor}: {reason}";

    void AddContext(string kind, string stepId, int execution, string text) => AddContext(new ContextEntry(kind, stepId, execution, text));

    void AddContext(ContextEntry entry)
    {
        State.Context.Add(entry with { Text = RunContexts.Bounded(entry.Text, RunContexts.MaxEntryBytes - Encoding.UTF8.GetByteCount(entry.Lead)) });
        if (State.Context.Count > RunContexts.MaxEntries)
            State.Context.RemoveRange(0, State.Context.Count - RunContexts.MaxEntries);
    }
}
