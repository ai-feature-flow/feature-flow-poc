using System.Text.Json;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;

namespace FeatureFlow.Interpreter;

/// <summary>
/// Restarting an ended run: a new run that goes on from the state the ended one left, at a step a person
/// chose. The ended run is not changed.
/// </summary>
public sealed partial class RunCore
{
    static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    /// <summary>An ended run's state as the engine stores it for a restart.</summary>
    public static string WriteState(CarriedCore state) => JsonSerializer.Serialize(state, StateJson);

    public static CarriedCore ReadState(string text) =>
        JsonSerializer.Deserialize<CarriedCore>(text, StateJson) ?? throw new FormatException("a run's state is empty");

    /// <summary>
    /// The core of the run <paramref name="runId"/> that restarts an <paramref name="ended"/> one, or why it cannot. It keeps the
    /// plan with its patches, every step's executions, outputs and artifacts, the findings counts, the run context and the
    /// work branch. Attempts are counted afresh, and breakpoints and skips not yet reached stay with the ended run. It enters
    /// the step as a go to does, with the same refusals (<see cref="RunOverrides.MoveError"/>): not past a protected step that was still to
    /// run unless the person confirmed it, and not into a parallel that was still running its branches. With no step, or the plan's first, nothing is
    /// refused: the plan runs from its start. A parallel or chain that had not completed keeps its succeeded branches.
    /// </summary>
    public static (RunCore? Core, Refused? Refusal) Restart(LibrarySet libraries, LibraryReference template, CarriedCore ended, string runId, RestartPoint at,
        RunOptions? options = null, IReadOnlyDictionary<string, string>? defaultBranches = null)
    {
        RunCore core;
        try
        {
            var branch = Resume(libraries, template, ended, options).WorkBranch();
            core = Resume(libraries, template, ended with
            {
                Run = ended.Run with { Id = runId, WorkBranch = branch, DefaultBranches = defaultBranches },
                Status = RunStatus.Running.Name(),
                Steps = ended.Steps.ToDictionary(s => s.Key, s => s.Value with { AttemptsUsed = 0, RacesUsed = 0, AttemptsGranted = 0 }),
                Pending = (ended.StoppedAt ?? []).Select(id => new CarriedEntry(id, false)).ToList(),
                RunAttempts = 0,
                RunCeilingGranted = 0,
                Breakpoints = null,
                Skips = null,
                Overrides = null,
                Closed = null,
                RevisionsTaken = 0,
                StoppedAt = null,
            }, options);
        }
        catch (InvalidOperationException e)
        {
            return (null, e.Message);
        }

        if (core.Plan.Steps.Count == 0)
            return (null, "the plan has no steps");
        var first = core.Plan.Steps[0].Id;
        var move = new RunMoved(
            at.StepId is { } step ? core.run.FindIn(step) ?? step : first, false, false, at.Actor, at.Reason, new Impact(at.Skips ?? [], []));
        // The ended run has stopped, so nothing is left to cancel.
        if (move.StepId != first && core.overrides.MoveError(move, []) is { } error)
            return (null, error);
        core.EnterRestarted(move);
        return (core, null);
    }

    void EnterRestarted(RunMoved move)
    {
        overrides.Move(move);
        // What the move stopped is the ended run's, on its own timeline; what it passed over is this run's.
        run.State.Trace.RemoveAll(t => t.Kind != "passed_over");
        run.Trace("restarted", move.StepId, RunData.By(move.Actor, move.Reason));
        var target = run.StepById(move.StepId)!;
        var unfinished = target.Container is not null && run.State.Containers.ContainsKey(target.Id)
            && run.State.Steps.GetValueOrDefault(target.Id)?.Current?.Outcome != "completed";
        // The parallels and chains whose succeeded branches do not run again: the target, and those it is in.
        var keeping = new List<string>(unfinished ? [target.Id] : []);
        for (var lane = target.Lane; lane.Length > 0; lane = run.StepById(keeping[^1])?.Lane ?? "")
            keeping.Add(lane[..lane.LastIndexOf('#')]);
        bool Kept(Step step) => keeping.Any(id => run.BranchOf(step, id) is { } branch && branch != run.BranchOf(target, id)
            && run.State.Containers[id].Branches[branch] == BranchStatus.Succeeded);
        // For people: the steps before the target and those in the branches it keeps show as done.
        var before = true;
        foreach (var step in run.Plan.AllSteps)
        {
            before &= step.Id != target.Id;
            if ((before || Kept(step)) && !keeping.Contains(step.Id) && run.State.Steps.GetValueOrDefault(step.Id)?.Current is { Outcome: { } outcome } kept)
                run.Trace(new TraceEntry("kept", step.Id, outcome) { Outcome = outcome, NothingToDo = kept.NothingToDo });
        }

        if (!unfinished)
            return;
        run.State.Pending.Clear();
        joins.Reopen(target);
        FinishJoin(target, joins.ResumeUnfinished(target, "restarted"));
    }
}
