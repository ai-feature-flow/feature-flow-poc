namespace FeatureFlow.Interpreter;

/// <summary>One execution of a step: its outcome, outputs and artifact references.</summary>
public sealed class Execution
{
    public required int Number { get; init; }
    public string? Outcome { get; set; }

    /// <summary>A person skipped the step: it ended with <see cref="Outcome"/> without running.</summary>
    public bool Skipped { get; set; }

    /// <summary>Why the engine action had nothing to do, or null: it ran, and ended with <see cref="Outcome"/>.</summary>
    public string? NothingToDo { get; set; }

    /// <summary>
    /// An engine action's answered decision in this execution (<see cref="ActionDecisions.Approve"/> or
    /// <see cref="ActionDecisions.MergeAnyway"/>), or null.
    /// </summary>
    public string? ActionAnswer { get; set; }

    /// <summary>Who answered the decision step in this execution, as the API authenticated them, or null: what its artifacts are attributed to.</summary>
    public string? AnsweredBy { get; set; }

    public Dictionary<string, object?> Outputs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Artifacts { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// When <see cref="Artifacts"/> were last added to, in the run's order of production
    /// (<see cref="RunState.ArtifactsProduced"/>); 0 when it holds none.
    /// </summary>
    public long ArtifactsAt { get; set; }
}

/// <summary>A step's counters and its current and previous executions.</summary>
public sealed class StepRecord
{
    /// <summary>Executions started: <c>steps.&lt;id&gt;.executions</c>.</summary>
    public int Executions { get; set; }

    /// <summary>Attempts used against the step's allowance.</summary>
    public int AttemptsUsed { get; set; }

    /// <summary>For <c>scm.merge</c>: executions that ended <c>base_moved</c>, against <see cref="RunCore.RaceAllowance"/>.</summary>
    public int RacesUsed { get; set; }

    /// <summary>Attempts a person granted at an intervention, added to the step's allowance and race allowance.</summary>
    public long AttemptsGranted { get; set; }

    /// <summary>The last execution that ended with a success-class outcome, or 0: where the step's retry causes start.</summary>
    public int LastSuccess { get; set; }

    public Execution? Current { get; set; }
    public Execution? Previous { get; set; }

    /// <summary>
    /// The latest artifact of each name from the executions before <see cref="Current"/>: what <c>from: previous</c> reads,
    /// so an execution without artifacts in between does not lose an earlier one.
    /// </summary>
    public SortedDictionary<string, string> EarlierArtifacts { get; } = new(StringComparer.Ordinal);

    /// <summary>When each of <see cref="EarlierArtifacts"/> was produced (<see cref="Execution.ArtifactsAt"/>), by name.</summary>
    public SortedDictionary<string, long> EarlierArtifactsAt { get; } = new(StringComparer.Ordinal);

    /// <summary>Moves the current execution aside to <see cref="Previous"/>, before a new one becomes current.</summary>
    public void MoveAside()
    {
        foreach (var (name, reference) in Current?.Artifacts ?? [])
        {
            EarlierArtifacts[name] = reference;
            EarlierArtifactsAt[name] = Current!.ArtifactsAt;
        }
        Previous = Current;
    }
}

public enum BranchStatus
{
    Waiting,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A <c>parallel</c> or chain that has been entered: the status of each branch, in branch order.</summary>
public sealed class ContainerRecord
{
    public required List<int> BranchIndexes { get; init; }
    public required List<BranchStatus> Branches { get; init; }
    public bool Active { get; set; } = true;
}

/// <summary>
/// A step a route has entered and the core has not yet started (the run's position). An entry that
/// <see cref="Resumes"/> restarts an interrupted execution (<see cref="StepInterrupted"/>) instead of starting a new one;
/// one <see cref="PastBreakpoint"/> was let through its step's breakpoint by a person's answer. <see cref="From"/> is the step
/// whose route made the entry, when a route did.
/// </summary>
public sealed record Entry(string StepId, bool CleanUp, bool Resumes = false, bool PastBreakpoint = false, string? From = null);

/// <summary>
/// The run's carried state. Every collection the core iterates is a list or an ordinal
/// sorted set, so the core's behaviour depends only on the plan and this state; dictionaries are only looked up.
/// </summary>
public sealed class RunState
{
    public RunStatus Status { get; set; } = RunStatus.Running;

    /// <summary>Plan revision: 1 at run start, one more for each applied patch.</summary>
    public int Revision => 1 + Patches.Count;

    public List<Model.Plans.PatchDocument> Patches { get; } = [];

    /// <summary>Every step id that has been in any revision, so that a patch cannot use one again for a different step.</summary>
    public SortedSet<string> IdHistory { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, StepRecord> Steps { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ContainerRecord> Containers { get; } = new(StringComparer.Ordinal);
    public List<Entry> Pending { get; } = [];
    public List<string> InFlight { get; } = [];
    public List<OpenWait> Waits { get; } = [];

    /// <summary>Waits that have closed, and how; carried, so an answer repeated after a hand-over is still a duplicate.</summary>
    public List<ClosedWait> Closed { get; } = [];

    /// <summary>Waits opened and closed since the shell last recorded them, in order; the shell drains it (not carried).</summary>
    public List<WaitChange> WaitChanges { get; } = [];

    /// <summary>The child runs this run's <c>run.child</c> steps started and that have not ended, in start order.</summary>
    public List<ChildRun> Children { get; } = [];

    /// <summary>Artifacts steps produced since the shell last recorded them, for the artifact index; the shell drains it (not carried).</summary>
    public List<ProducedArtifact> Produced { get; } = [];

    /// <summary>How many times the run's steps and answers have added artifacts: the stamp that orders them (<see cref="Execution.ArtifactsAt"/>).</summary>
    public long ArtifactsProduced { get; set; }

    /// <summary>Attempts used by every step of the run, against the run ceiling.</summary>
    public long RunAttempts { get; set; }

    /// <summary>Attempts granted at interventions, added to the run ceiling as well as to the step's allowance.</summary>
    public long RunCeilingGranted { get; set; }

    public Dictionary<string, long> Findings { get; } = new(StringComparer.Ordinal);

    /// <summary>The ledger version <see cref="Findings"/> was read at; older counts are not applied over newer ones.</summary>
    public long FindingsVersion { get; set; }
    public List<TraceEntry> Trace { get; } = [];
    public int NextWaitNumber { get; set; } = 1;

    /// <summary>Steps with a breakpoint set.</summary>
    public SortedSet<string> Breakpoints { get; } = new(StringComparer.Ordinal);

    /// <summary>Steps a person skipped that have not yet been reached, with the outcome each ends with.</summary>
    public SortedDictionary<string, string> Skips { get; } = new(StringComparer.Ordinal);

    /// <summary>Overrides applied, in order, by the API's id.</summary>
    public List<AppliedOverride> Overrides { get; } = [];

    /// <summary>The run's mid-run library overrides: its lock entries.</summary>
    public List<LibraryOverrideEntry> LibraryOverrides { get; } = [];

    /// <summary>
    /// What the next agent is told: reports' summaries, people's answers and work failures, oldest first, at most
    /// <see cref="RunContexts.MaxEntries"/>.
    /// </summary>
    public List<ContextEntry> Context { get; } = [];

    /// <summary>
    /// Where the run was when it ended: every position it left and the step that ended it. Empty until then. A restart goes
    /// on from here (<see cref="RunCore.Restart"/>).
    /// </summary>
    public List<string> StoppedAt { get; } = [];
}
