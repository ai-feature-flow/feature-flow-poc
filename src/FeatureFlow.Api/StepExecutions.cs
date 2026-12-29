using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api;

/// <summary>A step's executions, and what one has staged, as the run's timeline and agent events record them.</summary>
static class StepExecutions
{
    /// <summary>The timeline kinds that end a step's execution, as the console's step page has read them (B1).</summary>
    public static readonly HashSet<string> ExecutionEnds = new(StringComparer.Ordinal)
        { "completed", "auto_resolved", "attempt_failed", "retried", "exhausted", "escalated", "cancelled", "interrupted" };

    const string PatchStaged = "patch_staged";
    const string PatchWithdrawn = "patch_withdrawn";

    /// <summary>An execution of a step as the timeline records it: its number, when it started and ended, its outcome and the step entered next.</summary>
    public sealed record ExecutionRun(int Number, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string? Outcome, string? Then);

    /// <summary>
    /// The step's executions from the timeline: one per <c>started</c>, numbered as it says, else
    /// in order; each ended by the first entry of <see cref="ExecutionEnds"/> after it, with its outcome as the console
    /// shows it (the outcome for <c>completed</c>, else the kind and its detail) and the next step the run entered.
    /// </summary>
    public static List<ExecutionRun> RunsOf(IReadOnlyList<TimelineRecord> timeline, string step)
    {
        var ordered = timeline.OrderBy(t => t.Sequence).ToList();
        var list = new List<ExecutionRun>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.StepId != step)
                continue;
            if (e.Kind == "started")
                list.Add(new ExecutionRun(e.Execution ?? list.Count + 1, e.At, null, null, null));
            else if (ExecutionEnds.Contains(e.Kind) && list.Count > 0 && list[^1].EndedAt is null)
            {
                var outcome = e.Kind == "completed" ? e.Outcome ?? "completed" : e.Detail is { Length: > 0 } d ? $"{e.Kind}: {d}" : e.Kind;
                var next = ordered.Skip(i + 1).FirstOrDefault(n => n.StepId.Length > 0 && n.StepId != step)?.StepId;
                list[^1] = list[^1] with { EndedAt = e.At, Outcome = outcome, Then = next };
            }
        }

        return list;
    }

    /// <summary>
    /// The step's executions as the engine numbers them, for its pending instructions (<c>StepSpecs.CausesOf</c>): the number of
    /// its last execution that ended with a success-class outcome (any outcome when the plan does not hold the step), and the
    /// execution current at a moment, from the last <c>started</c> (or <c>skipped</c> or <c>entered</c>, which also begin
    /// one) at or before it, 0 before the first. The engine records an instruction at the execution current when it is
    /// given and keeps it while that is at least the last success's, so one given while an execution runs outlasts its success.
    /// </summary>
    public static (int LastSuccess, Func<DateTimeOffset, int> ExecutionAt) ExecutionsOver(IReadOnlyList<TimelineRecord> timeline, string step, Step? planned)
    {
        var marks = new List<(DateTimeOffset At, int Execution)>();
        int current = 0, lastSuccess = 0;
        foreach (var t in timeline.Where(t => t.StepId == step).OrderBy(t => t.Sequence))
        {
            if (t.Kind == "started")
                current = t.Execution ?? current + 1;
            else if (t.Kind is "skipped" or "entered")
                current++;
            else if (t.Kind == "completed" && (planned is null || planned.Outcomes().Any(o => o.Name == t.Outcome && o.Class == OutcomeClass.Success)))
                lastSuccess = current;
            marks.Add((t.At, current));
        }

        return (lastSuccess, at => marks.LastOrDefault(m => m.At <= at).Execution);
    }

    /// <summary>The patch an execution's agent has staged: its last <c>patch_staged</c> unless a <c>patch_withdrawn</c> came after; null otherwise.</summary>
    public static StagedPatchView? StagedOf(int execution, IReadOnlyList<AgentEventRecord> events) =>
        events.LastOrDefault(e => e.Kind is PatchStaged or PatchWithdrawn) is { Kind: PatchStaged, Data.Patch: { } s } last
            ? new StagedPatchView(execution, s.Target, s.Revision, s.Patch, last.At)
            : null;
}
