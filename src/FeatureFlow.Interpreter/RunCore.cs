using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Validation;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The interpreter's pure core (docs/02 section 2.1; LOG 66): which steps are ready, starting them, applying
/// what happened, routing, attempt allowances and ceilings, joins, and patches. It does no I/O and reads no
/// clock: its behaviour is a function of the plan, the run's options and the inputs it is given. A shell (the
/// Temporal workflow, or the re-drive runner) calls <see cref="Advance"/>, carries out the commands, and gives
/// back what happened through <see cref="Apply"/>.
/// </summary>
public sealed partial class RunCore
{
    readonly RunData run;
    readonly Waits waits;
    readonly RunPosition position;
    readonly ProtectedSteps protectedSteps;
    readonly Joins joins;
    readonly ArtifactLookup lookup;
    readonly PlanPatches patches;
    readonly Evaluator evaluator;
    readonly StepSpecs specs;
    readonly RunRecords records;
    readonly AgentPlans agentPlans;
    readonly Answers answers;
    readonly Sessions sessions;
    readonly RunOverrides overrides;

    RunCore(Plan plan, RunInfo info, RunOptions options, LibrarySet? libraries, LibraryReference? template, IFindingsSource? findings)
    {
        run = new RunData(info, options, libraries, template, findings);
        waits = new Waits(run);
        position = new RunPosition(run, waits);
        protectedSteps = new ProtectedSteps(run, position);
        joins = new Joins(run, position);
        lookup = new ArtifactLookup(run);
        patches = new PlanPatches(run, position, protectedSteps, waits);
        evaluator = new Evaluator(run, () => specs!.WorkBranch());
        specs = new StepSpecs(run, waits, lookup, patches, evaluator);
        records = new RunRecords(run, waits, lookup, specs);
        overrides = new RunOverrides(run, waits, position, protectedSteps, patches);
        sessions = new Sessions(run, lookup, specs);
        answers = new Answers(run, waits, protectedSteps, overrides);
        agentPlans = new AgentPlans(run, position, patches);
        run.SetPlan(plan);
        foreach (var step in plan.AllSteps)
            run.State.IdHistory.Add(step.Id);
    }

    public Plan Plan => run.Plan;
    public RunInfo Run => run.Info;
    public RunState State => run.State;
    public Step? StepById(string id) => run.StepById(id);
    public int Executions(string stepId) => run.Executions(stepId);
    public string StepKey(string stepId, int execution) => run.StepKey(stepId, execution);
    public long Allowance(Step step) => run.Allowance(step);
    public string? ChildStep(string workflowId) => run.ChildStep(workflowId);
    public AgentPlanView AgentPlan(AgentPlanQuery query) => agentPlans.AgentPlan(query);
    public PatchPreview PreviewPatch(PatchPreviewQuery query) => agentPlans.PreviewPatch(query);
    public PatchPreview PreviewChildPatch(ChildPatchPreviewQuery query) => agentPlans.PreviewChildPatch(query);
    public static AgentPlanView PlanUnavailable(string runId, string? message) => AgentPlans.PlanUnavailable(runId, message);
    public static PatchPreview PreviewUnavailable(int revision, string message) => AgentPlans.PreviewUnavailable(revision, message);
    public AnswerRoute Route(AnswerArgs a, bool submitting = false) => answers.Route(a, submitting);
    public static string Key(AnswerArgs a) => Answers.Key(a);
    public Step? SessionStep(string waitId) => sessions.SessionStep(waitId);
    public (string Repository, string Folder) SessionWorkspace(string stepId) => sessions.SessionWorkspace(stepId);
    public SessionFacts SessionFacts(string stepId) => sessions.SessionFacts(stepId);
    public SessionImport SessionImport(string stepId) => sessions.SessionImport(stepId);
    public (string? Target, string? Session, string? Error) CheckTarget(SessionCheckArgs check, bool draining, Func<string, bool> submitting) =>
        sessions.CheckTarget(check, draining, submitting);
    public void NoteCheckInputs(string stepId, string? digest) => sessions.NoteCheckInputs(stepId, digest);
    public static readonly IReadOnlyList<string> StepKeys = RunOverrides.StepKeys;
    public const int MaxInstructionBytes = RunOverrides.MaxInstructionBytes;
    public RunSteering Steering(IReadOnlyList<string> variants) => overrides.Steering(variants);
    public AnswerRoute RouteOverride(OverrideArgs o) => overrides.RouteOverride(o);
    public Refused? SteeringCheck(RunInput input) => overrides.SteeringCheck(input);
    public string? LibraryItemError(string item) => overrides.LibraryItemError(item);
    public (string Library, string Path)? LibraryFile(string item) => overrides.LibraryFile(item);
    public IReadOnlyList<string> ProtectedResolving(string item) => overrides.ProtectedResolving(item);
    public IReadOnlyList<TraceEntry> TakeTimeline() => records.TakeTimeline();
    public IReadOnlyList<ProducedArtifact> TakeProduced() => records.TakeProduced();
    public IReadOnlyList<PlanSource> TakeRevisions() => records.TakeRevisions();
    public IReadOnlyList<StepCounters> TakeStepCounters() => records.TakeStepCounters();
    public (IReadOnlyList<WaitShown> Waits, IReadOnlyList<QuestionClosed> Questions) TakeWaitChanges() => records.TakeWaitChanges();
    public IReadOnlyList<WaitView> WaitViews() => records.WaitViews();
    public WaitDescription Describe(OpenWait wait) => records.Describe(wait);
    public const int MaxPatchPrompt = RunRecords.MaxPatchPrompt;
    public static string BlockYaml(YNode node) => YamlBlocks.BlockYaml(node);
    public (StepSpec? Spec, string? Error) StepSpec(string stepId, bool atStart = true) => specs.StepSpec(stepId, atStart);
    public (ChildSpec? Spec, string? Error) ChildSpec(string stepId, int execution) => specs.ChildSpec(stepId, execution);
    public ScopeFacts ScopeFacts(string stepId, (string SessionStepId, IReadOnlyDictionary<string, string> Artifacts)? submitted = null) => specs.ScopeFacts(stepId, submitted);
    public Dictionary<string, object?> ResolveInputs(string stepId) => specs.ResolveInputs(stepId);
    public Dictionary<string, object?> ChildParameters(string template, IReadOnlyDictionary<string, object?> given) => specs.ChildParameters(template, given);
    public string? ResolveRepository(string stepId) => specs.ResolveRepository(stepId);
    public string? RenderPrompt(string stepId, string value) => specs.RenderPrompt(stepId, value);
    public string WorkBranch() => specs.WorkBranch();
    public bool WaitsBetweenReads(string stepId) => specs.WaitsBetweenReads(stepId);
    public bool IsSuccess(string stepId, string outcome) => specs.IsSuccess(stepId, outcome);
    public IReadOnlyList<string> StepsRun() => specs.StepsRun();
    public IReadOnlyList<ConsumedArtifact> Consumed(string stepId) => lookup.Consumed(stepId);
    public string? MissingConsumed(string stepId) => lookup.MissingConsumed(stepId);
    public (string? Name, string? Reference) ExpandList(string stepId, IReadOnlyDictionary<string, object?> inputs) => lookup.ExpandList(stepId, inputs);
    public IReadOnlyList<string> PullRequestsOpened() => lookup.PullRequestsOpened();
    public static string? OutputType(Step step, string name) => StepContracts.OutputType(step, name);
    public static Dictionary<string, object?> ZeroOutputs(Step step) => StepContracts.ZeroOutputs(step);
    public static IReadOnlyList<string> Promised(Step step, string outcome) => StepContracts.Promised(step, outcome);
    public bool IsCurrent(string stepId, int execution) => position.IsCurrent(stepId, execution);
    public bool IsBusy(string stepId) => position.IsBusy(stepId);
    public IReadOnlyList<Command> Timers() => waits.Timers();
    public string? ActionDecisionTypeOf(string stepId) => waits.ActionDecisionTypeOf(stepId);
    public string? ActionDecisionState(string stepId) => waits.ActionDecisionState(stepId);

    /// <summary>
    /// Loads and validates the template with the run's parameters and repositories (plan revision 1), and
    /// enters its first step. Returns the load diagnostics; the core is null when any blocks.
    /// </summary>
    public static (RunCore? Core, IReadOnlyList<Diagnostic> Diagnostics) Start(
        LibrarySet libraries, LibraryReference template, RunInfo run, RunOptions? options = null, IFindingsSource? findings = null)
    {
        var diagnostics = new DiagnosticBag();
        var plan = RunData.Load(libraries, template, run, [], diagnostics);
        if (plan is not null)
            CheckRun(plan, run, diagnostics);
        if (plan is null || diagnostics.HasErrors)
            return (null, diagnostics);
        var core = new RunCore(plan, run, options ?? new RunOptions(), libraries, template, findings);
        core.Begin();
        return (core, diagnostics);
    }

    /// <summary>
    /// The state to carry. Commands not yet taken would be lost, so the shell takes them first
    /// (<see cref="Flush"/>); a snapshot of a running run with commands outstanding is refused. An ended run's are only
    /// cancellations, which its state does not need (<see cref="Restart"/>).
    /// </summary>
    public CarriedCore Snapshot()
    {
        if (run.Outbox.Count > 0 && run.State.Status == RunStatus.Running)
            throw new InvalidOperationException("take the outstanding commands before taking a snapshot");
        return CarriedCore.From(run, records.RevisionsTaken);
    }

    /// <summary>
    /// Rebuilds a core from carried state: the template is loaded with the carried patches, and the state is
    /// restored as it was. Nothing is entered; the shell calls <see cref="Advance"/>.
    /// </summary>
    public static RunCore Resume(LibrarySet libraries, LibraryReference template, CarriedCore carried, RunOptions? options = null, IFindingsSource? findings = null)
    {
        var info = carried.Run.ToRunInfo();
        var patches = carried.Patches.Select(PatchReader.ReadWritten).ToList();
        var diagnostics = new DiagnosticBag();
        var plan = RunData.Load(libraries, template, info, patches, diagnostics);
        if (plan is null || diagnostics.HasErrors)
            throw new InvalidOperationException("the carried plan does not load: " + string.Join("; ", diagnostics.Where(d => d.Blocks).Take(5)));

        var core = new RunCore(plan, info, options ?? new RunOptions(), libraries, template, findings);
        carried.RestoreTo(core.State, patches);
        core.records.RevisionsTaken = carried.RevisionsTaken;
        return core;
    }

    /// <summary>Runs an already loaded plan, valid or not, without patches. For tests of the run-time rules.</summary>
    public static RunCore FromPlan(Plan plan, RunInfo run, RunOptions? options = null, IFindingsSource? findings = null)
    {
        var core = new RunCore(plan, run, options ?? new RunOptions(), null, null, findings);
        core.Begin();
        return core;
    }

    /// <summary>What the API checks before a root run starts: the problems that refuse it, and the run's tracker issue.</summary>
    public sealed record StartCheck(IReadOnlyList<string> Problems, string? TrackerIssue);

    /// <summary>
    /// Before a root run starts: checks 18 and 38 alone, so the API refuses a start that the engine would refuse for its
    /// parameters or repositories, with the same messages (LOG 495); and the run's tracker issue (LOG 501), the value of the parameter the template names
    /// in <c>metadata.tracker_parameter</c>, or <c>run.TrackerIssue</c> when it names none. A requested tracker issue that is
    /// not that value is refused. A template that does not load is left to the engine, which reports why.
    /// </summary>
    public static StartCheck CheckStart(LibrarySet libraries, LibraryReference template, RunInfo run)
    {
        var d = new DiagnosticBag();
        if (PlanLoader.LoadTemplate(libraries, template, new DiagnosticBag(), new LoadOptions(run.Parameters, run.Repositories, [])) is not { } plan)
            return new StartCheck([], run.TrackerIssue);
        CheckRun(plan, run, d);
        var problems = d.Where(x => x.Blocks).Select(x => x.Message).ToList();
        if (plan.Document.TrackerParameter is not { } name
            || (run.Parameters.GetValueOrDefault(name) ?? plan.Document.Parameter(name)?.Default) is not YScalar { IsNull: false } value)
            return new StartCheck(problems, run.TrackerIssue);
        if (run.TrackerIssue is { } requested && requested != value.Text)
            problems.Add($"tracker_issue '{requested}' is not parameter {name} '{value.Text}', which is this template's tracker issue; give only {name}");
        return new StartCheck(problems, value.Text);
    }

    /// <summary>The checks of a template against what its run is given: 18, its parameters, and 38, its repositories.</summary>
    static void CheckRun(Plan plan, RunInfo run, DiagnosticBag d)
    {
        CheckParameters(plan, run, d);
        if (plan.Document.MultiRepositoryTemplate is { } several && run.Repositories.Count > 1)
            d.Add(Checks.OneRepository, $"{plan.Document.Reference} delivers one repository, but the run has {run.Repositories.Count} "
                + $"({string.Join(", ", run.Repositories)}); use {several.Text} for several", several.Location);
    }

    /// <summary>
    /// Check 18 at run start: every required parameter is bound, and every literal value has its declared type,
    /// a <c>number</c> being a whole number (LOG 76). A value given by an expression is checked when it is read.
    /// </summary>
    static void CheckParameters(Plan plan, RunInfo run, DiagnosticBag d)
    {
        foreach (var decl in plan.Document.Parameters)
        {
            var node = run.Parameters.GetValueOrDefault(decl.Name) ?? decl.Default;
            if (node is null)
            {
                if (decl.Required)
                    d.Add(Checks.RequiredParameters, $"required parameter '{decl.Name}' is not bound", decl.Location);
                continue;
            }

            if (node.IsSingleKeyMap("expr", out _))
                continue;
            try
            {
                Values.FromNode(node, decl.Type);
            }
            catch (EvaluationException e)
            {
                d.Add(Checks.RequiredParameters, $"parameter '{decl.Name}' ({decl.Type}): {e.Message}", node.Location);
            }
        }
    }

    void Begin()
    {
        if (run.Plan.Steps.Count == 0)
            position.End(RunStatus.Incomplete, "", "the plan has no steps");
        else
            run.State.Pending.Add(new Entry(run.Plan.Steps[0].Id, false));
    }

    /// <summary>
    /// Starts every ready step and returns what the shell must do. When nothing is ready, in flight or waiting
    /// for a person and no end route was reached, the run is <c>incomplete</c> (F9).
    /// </summary>
    public IReadOnlyList<Command> Advance()
    {
        enteredWithoutProgress.Clear();
        while (run.State.Status == RunStatus.Running)
        {
            var index = run.State.Pending.FindIndex(e => !run.State.InFlight.Contains(e.StepId) && !WaitingOn(e.StepId));
            if (index < 0)
                break;
            var entry = run.State.Pending[index];
            run.State.Pending.RemoveAt(index);
            Enter(entry);
        }

        if (run.State.Status == RunStatus.Running && run.State.Pending.Count == 0 && run.State.InFlight.Count == 0 && run.State.Waits.Count == 0)
            position.End(RunStatus.Incomplete, "", "nothing is ready, running or waiting, and no end route was reached");

        var commands = run.Outbox.ToList();
        run.Outbox.Clear();
        return commands;
    }

    /// <summary>
    /// Steps entered since the core last started a step or opened a wait. Entering one twice means routing has
    /// gone round a cycle without running anything, for example an exhausted step routed back into itself: the
    /// core escalates instead, so one <see cref="Advance"/> always returns.
    /// </summary>
    readonly HashSet<string> enteredWithoutProgress = new(StringComparer.Ordinal);

    void Progressed() => enteredWithoutProgress.Clear();

    bool WaitingOn(string stepId) => run.State.Waits.Any(w => w.StepId == stepId && w.Kind is WaitKind.Gate or WaitKind.Breakpoint && !waits.IsActionDecision(w));

    // ---- What the shell reads and notes (docs/02 section 2.1; ShellRuleTests) ----------------------

    /// <summary>The run's status.</summary>
    public RunStatus Status => run.State.Status;

    /// <summary>The child runs started and not yet ended.</summary>
    public IReadOnlyList<ChildRun> Children => run.State.Children;

    /// <summary>The steps whose activity or child is running.</summary>
    public IReadOnlyList<string> InFlight => run.State.InFlight;

    /// <summary>The timeline entries not yet recorded, in order.</summary>
    public IReadOnlyList<TraceEntry> Timeline => run.State.Trace;

    /// <summary>
    /// Notes on the timeline what the shell saw happen outside the core: an activity's warning or failure, a session's or a
    /// tracker's result, a hand-over. Changes no routing.
    /// </summary>
    public void Note(string kind, string stepId, string? detail = null) => run.Trace(kind, stepId, detail);

    // ---- Entering a step --------------------------------------------------------------------------

    void Enter(Entry entry)
    {
        if (run.StepById(entry.StepId) is not { } step)
        {
            Intervene(entry.StepId, null, $"step {entry.StepId} is not in plan revision {run.State.Revision}");
            return;
        }

        if (entry.Resumes)
        {
            ResumeExecution(step);
            return;
        }

        if (!enteredWithoutProgress.Add(step.Id))
        {
            Intervene(step.Id, null, $"routing returned to {step.Id} without running any step, for example an exhausted step routed back into a cycle");
            return;
        }

        joins.Reopen(step);
        if (run.State.Skips.Remove(step.Id, out var skipped))
        {
            EndSkipped(step, skipped);
            return;
        }

        if (step.Container is not null)
        {
            if (Paused(entry, step))
                return;
            // A clean_up aimed at a container is the clean_up of the first step it starts: the step that touches the
            // repository and records where it started (re-check R3).
            FinishJoin(step, joins.EnterContainer(step, entry.CleanUp));
            return;
        }

        var record = run.Record(step.Id);
        if (step.ConsumesAttempts)
        {
            // F4: the allowance, the race allowance and the run ceiling are checked before every execution,
            // whatever route led here (docs/01 section 4).
            if (Exhausted(step, record) is { } reason)
            {
                record.MoveAside();
                record.Current = new Execution { Number = record.Executions, Outcome = Actions.AttemptsExhausted };
                run.Trace("exhausted", step.Id, reason);
                Route(step, Actions.AttemptsExhausted, SentBackBy(entry, step));
                return;
            }

            if (Paused(entry, step))
                return;

            // Re-entry clears the current outcome, outputs and artifacts; the earlier execution stays readable (DR12).
            CleanUpFor(entry, step);
            record.MoveAside();
            record.Executions++;
            record.Current = new Execution { Number = record.Executions };
            if (!CountsRaces(step))
                record.AttemptsUsed++;
            run.State.RunAttempts++;
            run.State.InFlight.Add(step.Id);
            run.TraceExecution("started", step.Id, record.Executions);
            run.Outbox.Add(Start(step, record.Executions));
            Progressed();
            return;
        }

        // A decision: no attempts (docs/01 section 3.2). Re-entry clears it like any step.
        if (Paused(entry, step))
            return;
        CleanUpFor(entry, step);
        record.MoveAside();
        record.Executions++;
        record.Current = new Execution { Number = record.Executions };
        run.TraceExecution("started", step.Id, record.Executions);
        if (step.Decision is { Auto: { } auto, Type: { } type } && run.Options.AutoResolve(type))
        {
            // The actor of an automatic answer is policy, never a person (docs/04 section 4.2).
            run.Trace("auto_resolved", step.Id, $"{auto} by {PeopleRoles.PolicyActor}");
            Finish(step, record, auto);
            return;
        }

        if (patches.ApprovedUnattended(step) is { } approved)
        {
            run.Trace("auto_resolved", step.Id, $"{approved} by {PeopleRoles.PolicyActor}, without a person ({patches.AutonomousLevel})");
            Finish(step, record, approved);
            return;
        }

        var gate = waits.AddWait(new OpenWait(waits.NewWaitId("gate"), WaitKind.Gate, step.Id, null, "decision"));
        run.Outbox.Add(new OpenGate(step.Id, record.Executions, gate.Id, step.Decision?.Session is not null));
        Progressed();
    }

    /// <summary>What starts a step's execution: its child run for a <c>run.child</c> step, else its activity (<see cref="StepSpec"/>).</summary>
    static Command Start(Step step, int execution) =>
        step.Descriptor?.Handling == ActionHandling.ChildRun ? new StartChild(step.Id, execution) : new StartStep(step.Id, execution);

    /// <summary>
    /// Starts an interrupted execution again (LOG 139). It is the same execution, not a new one, so the allowance is not
    /// checked and no attempt is counted (F4 counts executions); the shell gives it the same identity and records.
    /// </summary>
    void ResumeExecution(Step step)
    {
        var record = run.Record(step.Id);
        run.State.InFlight.Add(step.Id);
        run.TraceExecution("resumed", step.Id, record.Executions);
        run.Outbox.Add(Start(step, record.Executions));
        Progressed();
    }

    /// <summary>A <c>clean_up</c> route resets the branch only when the step will run, after the allowance check.</summary>
    void CleanUpFor(Entry entry, Step step)
    {
        if (!entry.CleanUp)
            return;
        run.Trace("clean_up", step.Id);
        run.Outbox.Add(new CleanUp(step.Id));
    }

    /// <summary>Whether the step merges (<see cref="ActionDescriptor.CountsRaces"/>): its executions count against races or attempts by how they ended (LOG 61).</summary>
    static bool CountsRaces(Step step) => step.Descriptor?.CountsRaces == true;

    /// <summary>How many races a merge may lose: the installation's default, held to the organisation's per-step ceiling (LOG 348).</summary>
    public long RaceAllowance => Math.Min(run.Options.DefaultRaces, run.Options.StepCeiling ?? long.MaxValue);

    /// <summary>
    /// What sent a step back when its allowance is spent: the run context's summary of the execution of another step whose route
    /// made the entry, such as <c>implement reported blocked: ...</c>, or null (LOG 510).
    /// </summary>
    string? SentBackBy(Entry entry, Step step) =>
        entry.From is { } from && from != step.Id && run.State.Steps.GetValueOrDefault(from) is { } source
            ? run.State.Context.LastOrDefault(c => c.Kind == ContextKinds.Summary && c.StepId == from && c.Execution == source.Executions)?.Line
            : null;

    string? Exhausted(Step step, StepRecord record)
    {
        var allowance = run.Allowance(step) + record.AttemptsGranted;
        if (record.AttemptsUsed >= allowance)
            return $"{record.AttemptsUsed} of {allowance} attempts used";
        var races = RaceAllowance + record.AttemptsGranted;
        if (CountsRaces(step) && record.RacesUsed >= races)
            return $"{record.RacesUsed} of {races} races lost (defaults.limits.races)";
        var ceiling = run.Options.RunCeiling + run.State.RunCeilingGranted;
        if (run.State.RunAttempts >= ceiling)
            return $"the run ceiling of {ceiling} attempts is reached";
        return null;
    }

    // ---- Inputs -----------------------------------------------------------------------------------

    public ApplyResult Apply(RunInput input)
    {
        if (run.State.Status != RunStatus.Running)
            // A proposal its step could never make is refused for that reason, even when its step's end also ended the run.
            return ApplyResult.Refused(input is LibraryOverrideProposed p && overrides.SteeringError(p) is { } why ? why.Error : $"the run has ended ({run.State.Status.Name()})");
        return input switch
        {
            StepCompleted c => Completed(c),
            StepFailed f => Failed(f),
            StepInterrupted i => Interrupted(i),
            DecisionAnswered a => Answered(a),
            ActionDecisionRequested r => RequestActionDecision(r),
            PatchProposed p => ProposeOutside(p),
            PatchAnswered p => PatchDecision(p),
            FindingsChanged f => SetFindings(f),
            InterventionAnswered i => Recover(i),
            RunAborted a => Abort(a),
            StepCannotAnswer s => CannotAnswer(s),
            ChildPatchProposed p => ProposeFromChild(p),
            ChildStarted c => StartedChild(c),
            ChildEnded e => EndedChild(e),
            QuestionOpened q => waits.OpenQuestion(q),
            QuestionAnswered q => waits.AnswerQuestion(q),
            WaitTimerFired t => waits.TimerFired(t),
            ReminderDue r => waits.Remind(r),
            GateSessionOpened s => waits.OpenSession(s),
            BreakpointSet or StepSkipped or AttemptsGranted or RoleChanged or LibraryOverridden or LibraryOverrideProposed or RunMoved or StepInstructed or WorkItemsRaised => overrides.Steer(input),
            _ => ApplyResult.Refused($"unknown input {input.GetType().Name}"),
        };
    }

    /// <summary>
    /// The commands produced since the last call, without entering any ready step. A shell that is draining for
    /// continue-as-new calls this instead of <see cref="Advance"/>, so it starts nothing new (docs/02 section 3).
    /// </summary>
    public IReadOnlyList<Command> Flush()
    {
        var commands = run.Outbox.ToList();
        run.Outbox.Clear();
        return commands;
    }

    ApplyResult SetFindings(FindingsChanged f)
    {
        if (f.Version < run.State.FindingsVersion)
            return ApplyResult.Ok;
        run.State.FindingsVersion = f.Version;
        foreach (var (name, count) in f.Counts)
            run.State.Findings[name] = count;
        return ApplyResult.Ok;
    }

    ApplyResult Completed(StepCompleted c)
    {
        if (run.StepById(c.StepId) is not { } step)
            return ApplyResult.Refused($"{c.StepId} is not a step of plan revision {run.State.Revision}");
        if (!run.State.InFlight.Contains(step.Id))
            return ApplyResult.Refused($"{step.Id} is not running");
        var errors = new List<string>();
        var outputs = StepContracts.CheckOutputs(step, c, errors);
        if (errors.Count > 0)
            return new ApplyResult(false, errors);

        if (c.PatchToParent)
        {
            // docs/03 section 9.4: the patch goes to the parent, and this step ends as reported.
            if (c.Patch is null)
                return ApplyResult.Refused($"{step.Id}: a patch to the parent needs a patch");
            if (patches.ParentRefusal(step) is { } refusal)
                return ApplyResult.Refused(refusal);
            var toParent = c.Patch with { ProposedBy = new Proposer("agent", step.Id) };
            c = c with { Patch = null, PatchToParent = false };
            var recordParent = run.Record(step.Id);
            position.LeaveInFlight(step.Id);
            Summarise(step, recordParent, c);
            foreach (var (name, value) in outputs)
                recordParent.Current!.Outputs[name] = value;
            lookup.Hold(step, recordParent, c.Artifacts);
            run.Trace("patch_to_parent", step.Id, toParent.Reason);
            run.Outbox.Add(new SendPatchToParent(step.Id, toParent));
            Finish(step, recordParent, c.Outcome, c.Summary);
            return ApplyResult.Ok;
        }

        // The proposer is the reporting step's form, never the document's claim (B2 of the M2 review).
        var patch = c.Patch is null ? null : c.Patch with { ProposedBy = new Proposer(PlanPatches.ProposerOf(step), step.Id) };
        PatchResult? result = null;
        if (patch is not null)
        {
            result = patches.Propose(patch, step);
            if (result.Status == PatchStatus.Rejected && patch.ProposedBy.Type == "agent")
            {
                // An invalid patch is an output contract error: the agent corrects it in correction turns
                // (docs/03 section 10.3; M4). Nothing is recorded and no attempt is used.
                return new ApplyResult(false,
                    result.Diagnostics.Where(d => d.Blocks).Select(d => $"{step.Id}: patch check {d.Check}: {d.Message}").ToList(), result);
            }
        }

        var record = run.Record(step.Id);
        position.LeaveInFlight(step.Id);
        Summarise(step, record, c);
        CloseActionDecision(step.Id, c.Outcome);
        foreach (var (name, value) in outputs)
            record.Current!.Outputs[name] = value;
        lookup.Hold(step, record, c.Artifacts);
        if (CountsRaces(step))
        {
            // LOG 61: an execution that lost a race counts against the race allowance, any other against attempts.
            if (c.Outcome == "base_moved")
                record.RacesUsed++;
            else
                record.AttemptsUsed++;
        }

        if (patch is null)
        {
            Finish(step, record, c.Outcome, c.Summary);
            return ApplyResult.Ok;
        }

        Ended(step, record, c.Outcome);
        switch (result!.Status)
        {
            case PatchStatus.Applied:
                Resume(patch, step.Id);
                break;
            case PatchStatus.Pending:
                break;
            case PatchStatus.Rejected:
                Intervene(step.Id, c.Outcome, "its patch was rejected: " + string.Join("; ", result.Diagnostics.Where(d => d.Blocks).Select(d => d.Message)));
                break;
        }

        return new ApplyResult(true, [], result);
    }

    /// <summary>An agent step's report summary goes into the run context, at most <see cref="RunContexts.MaxSummaryBytes"/> (LOG 19).</summary>
    void Summarise(Step step, StepRecord record, StepCompleted c)
    {
        if (step.Form == StepForm.Agent && !string.IsNullOrWhiteSpace(c.Summary))
            run.AddContext(new ContextEntry(ContextKinds.Summary, step.Id, record.Executions, RunContexts.Bounded(c.Summary.Trim(), RunContexts.MaxSummaryBytes))
                { ByStep = step.Id, Outcome = c.Outcome });
    }

    ApplyResult Failed(StepFailed f)
    {
        if (run.StepById(f.StepId) is not { } step || !run.State.InFlight.Contains(f.StepId))
            return ApplyResult.Refused($"{f.StepId} is not running");
        var record = run.Record(step.Id);
        if (f.Class == ErrorClass.Infrastructure)
        {
            // Free: the same execution is tried again and nothing is counted (docs/01 section 4).
            run.Trace("retried", step.Id, f.Reason);
            run.Outbox.Add(Start(step, record.Executions));
            return ApplyResult.Ok;
        }

        position.LeaveInFlight(step.Id);
        CloseActionDecision(step.Id, null);
        if (CountsRaces(step))
            record.AttemptsUsed++;
        run.Trace("attempt_failed", step.Id, f.Reason);
        // A work failure is the next attempt's to put right, so its agent is told why; an infrastructure retry is not (LOG 405).
        run.AddContext(ContextKinds.RetryCause, step.Id, record.Executions, $"attempt {record.Executions} of {step.Id} failed: {f.Reason}");
        run.State.Pending.Add(new Entry(step.Id, false));
        return ApplyResult.Ok;
    }

    ApplyResult Interrupted(StepInterrupted i)
    {
        if (run.StepById(i.StepId) is null || !run.State.InFlight.Contains(i.StepId))
            return ApplyResult.Refused($"{i.StepId} is not running");
        position.LeaveInFlight(i.StepId);
        run.State.Pending.Insert(0, new Entry(i.StepId, false, Resumes: true));
        run.Trace("interrupted", i.StepId, i.Reason);
        return ApplyResult.Ok;
    }

    ApplyResult Answered(DecisionAnswered a)
    {
        if (answers.GateAnswerError(a, out var wait) is { } error)
            return ApplyResult.Refused(error);
        var step = run.StepById(a.StepId)!;
        if (waits.IsActionDecision(wait!))
            return AnswerActionDecision(step, wait!, a);
        waits.RemoveWait(wait!, WaitEnds.Answered);
        var record = run.Record(step.Id);
        record.Current ??= new Execution { Number = record.Executions };
        record.Current.AnsweredBy = a.Actor;
        lookup.Hold(step, record, a.Artifacts);
        Finish(step, record, a.Outcome);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// Ends a step's execution with an outcome and routes it. <paramref name="said"/> is an agent's report summary: an outcome
    /// that escalates shows the person its start (<see cref="MaxEscalationSaidBytes"/>), so they can act on the agent's reason.
    /// </summary>
    void Finish(Step step, StepRecord record, string outcome, string? said = null)
    {
        record.Current ??= new Execution { Number = record.Executions };
        Ended(step, record, outcome);
        Route(step, outcome, said);
    }

    /// <summary>Ends a parallel or chain with the outcome its join decided, and routes it; nothing while the join is open (null).</summary>
    void FinishJoin(Step container, string? outcome)
    {
        if (outcome is not null)
            Finish(container, run.Record(container.Id), outcome);
    }

    /// <summary>Records the current execution's outcome; a success-class one is where the step's retry causes start again.</summary>
    void Ended(Step step, StepRecord record, string outcome)
    {
        record.Current!.Outcome = outcome;
        if (specs.IsSuccess(step.Id, outcome))
            record.LastSuccess = record.Executions;
        run.Trace(new TraceEntry("completed", step.Id, outcome) { Outcome = outcome });
    }

    /// <summary>How much of an agent's summary an escalation's text carries.</summary>
    public const int MaxEscalationSaidBytes = 500;

    // ---- Routing ----------------------------------------------------------------------------------

    void Route(Step step, string outcome, string? said = null)
    {
        var route = step.ResolvedRoutes.FirstOrDefault(r => r.Outcome == outcome);
        if (route is null)
        {
            // Nothing is entered. If nothing else is running, the run ends incomplete (F9).
            run.Trace("unrouted", step.Id, outcome);
            return;
        }

        var cache = new Dictionary<string, long>(StringComparer.Ordinal);
        long ReadFindings(string name)
        {
            if (!cache.TryGetValue(name, out var value))
                cache[name] = value = run.ReadFindings(name);
            return value;
        }

        try
        {
            Follow(route.Target, step, outcome, route.Class, ReadFindings, said);
        }
        catch (EvaluationException e)
        {
            // A step that cannot produce a trustworthy route raises an intervention (docs/04 section 1).
            run.Trace("evaluation_failed", step.Id, e.Message);
            Intervene(step.Id, outcome, "a route guard could not be evaluated: " + e.Message);
        }
    }

    void Follow(Resolved target, Step from, string outcome, OutcomeClass cls, Func<string, long> findings, string? said)
    {
        switch (target)
        {
            case ResolvedGuarded guarded:
                foreach (var (when, next) in guarded.Entries)
                    if (when is null || evaluator.Guard(when, findings))
                    {
                        Follow(next, from, outcome, cls, findings, said);
                        return;
                    }

                throw new EvaluationException("no guard held and the list has no fallback");
            case ResolvedStep to:
                // A failure's reason is the next execution's to put right, so it is addressed to the agent step it routes to (LOG 513).
                if (cls != OutcomeClass.Success && !string.IsNullOrWhiteSpace(said) && run.StepById(to.StepId) is { Form: StepForm.Agent })
                    run.AddContext(new ContextEntry(ContextKinds.RetryCause, to.StepId, run.Executions(to.StepId), said.Trim()) { ByStep = from.Id, Outcome = outcome });
                run.State.Pending.Add(new Entry(to.StepId, to.CleanUp, From: from.Id));
                break;
            case ResolvedEnd end:
                position.End(RunStatuses.Parse(end.Status) ?? RunStatus.Failed, from.Id, $"{outcome} -> end {end.Status}");
                break;
            case ResolvedEscalate:
                var reason = outcome == Actions.AttemptsExhausted ? "attempts exhausted" : $"{outcome} escalates";
                if (outcome == Actions.AttemptsExhausted && !string.IsNullOrWhiteSpace(said))
                    reason += $" ({RunContexts.Bounded(said.Trim(), MaxEscalationSaidBytes)})";
                else if (!string.IsNullOrWhiteSpace(said))
                    reason += ": " + RunContexts.Bounded(said.Trim(), MaxEscalationSaidBytes);
                Intervene(from.Id, outcome, reason);
                break;
            case ResolvedBranchEnd branchEnd:
                if (run.StepById(branchEnd.ContainerId) is { } container && run.BranchOf(from, branchEnd.ContainerId) is { } index)
                    FinishJoin(container, joins.BranchEnded(container, index, branchEnd.Class ?? cls));
                break;
            case ResolvedExit exit:
                throw new EvaluationException($"exit '{exit.Exit}' leaves a fragment run on its own; only templates run");
        }
    }

    void Intervene(string stepId, string? outcome, string reason)
    {
        var wait = waits.AddWait(new OpenWait(waits.NewWaitId("intervention"), WaitKind.Intervention, stepId, outcome, reason));
        run.Trace("escalated", stepId, reason);
        run.Outbox.Add(new RaiseIntervention(wait.Id, stepId, outcome, reason));
        Progressed();
    }

    /// <summary>
    /// Pauses before a step with a breakpoint (docs/02 section 2.1: after the allowance check, before the step starts), unless
    /// a person's answer let this entry through. The breakpoint decision keeps the entry's <c>clean_up</c>.
    /// </summary>
    bool Paused(Entry entry, Step step)
    {
        if (entry.PastBreakpoint || !run.State.Breakpoints.Contains(step.Id))
            return false;
        var wait = waits.AddWait(new OpenWait(waits.NewWaitId("breakpoint"), WaitKind.Breakpoint, step.Id, null, $"a person set a breakpoint before {step.Id}") { CleanUp = entry.CleanUp });
        run.Trace("paused", step.Id, wait.Id);
        Progressed();
        return true;
    }

    /// <summary>Ends a step with the outcome a person chose for it, without running it or using an attempt.</summary>
    void EndSkipped(Step step, string outcome)
    {
        var record = run.Record(step.Id);
        record.MoveAside();
        record.Executions++;
        record.Current = new Execution { Number = record.Executions, Skipped = true };
        run.Trace(new TraceEntry("skipped", step.Id, outcome) { Outcome = outcome });
        foreach (var id in protectedSteps.ProtectedInside(step))
            run.Trace("passed_over", id, $"{step.Id} was skipped");
        Progressed();
        Finish(step, record, outcome);
    }

    /// <summary>
    /// Routes an answer and applies it: the wait closes as answered, with the answer's key, actor and reason, the timeline says
    /// who answered and why, and the run context keeps it for the next agent (docs/04 section 3.5). A submission
    /// (<see cref="Submits"/>) needs the files the shell imported as <paramref name="imported"/>. A duplicate changes nothing.
    /// </summary>
    public ApplyResult Answer(AnswerArgs a, IReadOnlyDictionary<string, string>? imported = null)
    {
        RunInput input;
        switch (answers.Route(a))
        {
            case Duplicate:
                return ApplyResult.Ok;
            case Refused r:
                return ApplyResult.Refused(r.Error);
            case Submits when imported is null:
                return ApplyResult.Refused($"{a.WaitId}: a submission's files are imported by the run before it is answered");
            case Submits s:
                input = new DecisionAnswered(s.StepId, a.Outcome!, imported, a.Actor);
                break;
            case Applies p:
                input = p.Input;
                break;
            default:
                throw new InvalidOperationException("unknown route");
        }

        var wait = run.State.Waits.First(w => w.Id == a.WaitId);
        var said = $"{Answers.Key(a)} {RunData.By(a.Actor, a.Reason)}";
        // A person's answer and their reason go into the run context for the next agent; a question's answer is its agent's alone.
        var answered = wait.Kind == WaitKind.Question ? null : $"{records.Describe(wait).Type} at {wait.StepId}: {said}";
        var execution = run.Executions(wait.StepId);
        var result = Apply(input);
        if (!result.Accepted)
            return result;
        var at = run.State.Closed.FindLastIndex(c => c.Id == a.WaitId);
        if (at >= 0)
            run.State.Closed[at] = run.State.Closed[at] with { Key = Answers.Key(a), Actor = a.Actor, Reason = a.Reason };
        if (answered is null)
            run.Trace(new TraceEntry("question_answered", wait.StepId, $"{a.WaitId} by {a.Actor}") { WaitId = a.WaitId, Actor = a.Actor });
        else
        {
            run.Trace("answered", a.WaitId, said);
            run.AddContext(ContextKinds.Answer, wait.StepId, execution, answered);
        }

        return result;
    }

    /// <summary>
    /// Routes an override and applies it, then records it by its id with its result and notes it on the timeline. A library
    /// override (<see cref="StoresLibrary"/>) was applied by <see cref="LibraryOverridden"/> once the shell stored its content;
    /// its result is given as <paramref name="stored"/> and recorded without routing again. A duplicate changes nothing.
    /// </summary>
    public OverrideOutcome Override(OverrideArgs o, string? stored = null)
    {
        string result;
        var close = false;
        var running = o.StepId is not null && position.Running().Contains(o.StepId);
        if (stored is not null)
            result = stored;
        else
            switch (overrides.RouteOverride(o))
            {
                case Duplicate d:
                    return new(null, "duplicate: " + d.Result);
                case Refused r:
                    return new(r.Error);
                case StoresLibrary:
                    return new($"{o.OverrideId}: a library override's content is stored by the run before it is applied");
                case Applies { Input: RunAborted aborted }:
                    close = RunOverrides.Bool(o.Change, "close_pull_requests") == true;
                    Apply(aborted);
                    result = close ? "aborted; its open pull requests will be closed" : "aborted";
                    break;
                case Applies { Input: RunMoved moved }:
                    var (skipped, stopped) = overrides.Move(moved);
                    result = $"applied: continues at {run.FindIn(moved.StepId)}; {(skipped.Count == 0 ? "" : $"skipped {string.Join(", ", skipped)}; ")}"
                             + (stopped.Count == 0 ? "nothing was running" : "cancelled " + string.Join(", ", stopped));
                    break;
                case Applies p:
                    var applied = Apply(p.Input);
                    if (!applied.Accepted || applied.Patch is { Status: not PatchStatus.Applied })
                        return new(string.Join("; ", applied.Errors.Concat(applied.Patch?.Diagnostics.Where(d => d.Blocks).Select(d => $"check {d.Check}: {d.Message}") ?? [])));
                    result = o.Key switch
                    {
                        Overrides.Amend or Overrides.ChangeRole => $"applied: plan revision {run.State.Revision}",
                        Overrides.Skip when running => "applied: cancelled and skipped",
                        Overrides.Skip when run.State.Skips.ContainsKey(o.StepId!) => "applied: skipped when the run reaches it",
                        Overrides.Skip => "applied: skipped",
                        _ => "applied",
                    };
                    break;
                default:
                    throw new InvalidOperationException("unknown route");
            }

        if (overrides.ProtectedTouched(o) is { Count: > 0 } guarded)
            result += $" (protected: {string.Join(", ", guarded)})";
        run.State.Overrides.Add(new AppliedOverride(o.OverrideId, o.Key, result));
        run.Trace("override", o.StepId ?? "", $"{o.Key} {RunData.By(o.Actor, o.Reason)} -> {result}");
        return new(null, result, close);
    }

    ApplyResult Recover(InterventionAnswered i)
    {
        if (answers.RecoveryError(i, out var wait) is { } error)
            return ApplyResult.Refused(error.Error);
        var action = i.Action;
        if (action.Kind is RecoveryKind.GoTo or RecoveryKind.Replan)
            protectedSteps.PassOver([wait!.StepId], run.FindIn(action.StepId!)!, action.Skips);
        waits.RemoveWait(wait!, WaitEnds.Answered);
        run.Trace("recovered", wait!.StepId, action.Kind switch
        {
            RecoveryKind.GoTo or RecoveryKind.Replan => $"{action.Kind.ToString().ToLowerInvariant()} {action.StepId}{(action.CleanUp ? " (clean_up)" : "")}",
            RecoveryKind.GrantAttempts => $"grant {action.Attempts} attempt(s)",
            RecoveryKind.End => $"end {action.Status!.Value.Name()}",
            RecoveryKind.Continue => "continue",
            _ => "retry",
        });
        // At a breakpoint the paused step starts as it was entered, past its breakpoint this once.
        var resume = wait.Kind == WaitKind.Breakpoint ? new Entry(wait.StepId, wait.CleanUp, PastBreakpoint: true) : new Entry(wait.StepId, false);
        switch (action.Kind)
        {
            case RecoveryKind.Retry or RecoveryKind.Continue:
                run.State.Pending.Add(resume);
                break;
            case RecoveryKind.GrantAttempts:
                overrides.Grant(run.StepById(wait.StepId)!.ConsumesAttempts ? wait.StepId : null, action.Attempts);
                run.State.Pending.Add(resume);
                break;
            case RecoveryKind.GoTo or RecoveryKind.Replan:
                run.State.Pending.Add(new Entry(run.FindIn(action.StepId!)!, action.CleanUp));
                break;
            case RecoveryKind.End:
                position.End(action.Status!.Value, wait.StepId, "ended by a person at an intervention");
                break;
        }

        return ApplyResult.Ok;
    }

    ApplyResult Abort(RunAborted a)
    {
        position.End(RunStatus.Aborted, "", "aborted: " + a.Reason);
        return ApplyResult.Ok;
    }

    ApplyResult CannotAnswer(StepCannotAnswer s)
    {
        if (run.StepById(s.StepId) is null || !run.State.InFlight.Contains(s.StepId))
            return ApplyResult.Refused($"{s.StepId} is not running");
        position.LeaveInFlight(s.StepId);
        CloseActionDecision(s.StepId, null);
        Intervene(s.StepId, null, s.Reason);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// Opens the action's decision. The step's activity has ended, so the same execution is started again at once and goes
    /// on watching while the decision is open (<see cref="WaitingOn"/> does not hold it): no attempt is used.
    /// An earlier answer in the execution is spent: the new decision needs its own.
    /// </summary>
    ApplyResult RequestActionDecision(ActionDecisionRequested r)
    {
        if (run.StepById(r.StepId) is not { Form: StepForm.Action } step || !run.State.InFlight.Contains(r.StepId))
            return ApplyResult.Refused($"{r.StepId} is not a running action");
        if (waits.ActionDecisionOf(step.Id) is { } open)
            return ApplyResult.Refused($"{step.Id} already has a decision open ({open.Id})");
        run.Record(step.Id).Current!.ActionAnswer = null;
        var wait = waits.AddWait(new OpenWait(waits.NewWaitId("gate"), WaitKind.Gate, step.Id, null, r.Reason) { Options = r.Choices });
        position.LeaveInFlight(step.Id);
        run.State.Pending.Insert(0, new Entry(step.Id, false, Resumes: true));
        run.Trace("decision_opened", step.Id, $"{wait.Id} ({waits.ActionDecisionTypeOf(step.Id)}): {r.Reason}");
        Progressed();
        return ApplyResult.Ok;
    }

    /// <summary>
    /// A person answered the action's decision. Approve or merge anyway: the running watch is stopped and the same execution
    /// started again, now to merge. Reject: the step ends <c>declined</c> and its watch is cancelled (LOG 349); check again
    /// ends it <c>checks_failed</c> the same way.
    /// </summary>
    ApplyResult AnswerActionDecision(Step step, OpenWait wait, DecisionAnswered a)
    {
        if (Answers.ActionAnswerError(a, wait) is { } error)
            return ApplyResult.Refused(error);
        waits.RemoveWait(wait, WaitEnds.Answered);
        var record = run.Record(step.Id);
        var running = position.LeaveInFlight(step.Id);
        run.State.Pending.RemoveAll(e => e.StepId == step.Id && e.Resumes);
        if (running)
            run.Outbox.Add(new CancelStep(step.Id));
        if (a.Outcome is ActionDecisions.Approve or ActionDecisions.MergeAnyway)
        {
            record.Current!.ActionAnswer = a.Outcome;
            run.State.Pending.Insert(0, new Entry(step.Id, false, Resumes: true));
            return ApplyResult.Ok;
        }

        if (CountsRaces(step))
            record.AttemptsUsed++;
        Finish(step, record, a.Outcome == ActionDecisions.CheckAgain ? ActionDecisions.ChecksFailed : ActionDecisions.Declined);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// An action ended while its decision was open: the decision closes. Ended with an outcome (a person merged or closed
    /// the pull request on the code host) it is answered there, not through Feature Flow, and nothing else is raised (LOG 341).
    /// </summary>
    void CloseActionDecision(string stepId, string? outcome)
    {
        if (waits.ActionDecisionOf(stepId) is not { } wait)
            return;
        if (outcome is not null)
            run.Trace("answered", wait.Id, $"on the code host, not through Feature Flow: {stepId} ended {outcome} before {waits.ActionDecisionTypeOf(stepId)} was answered");
        waits.CloseWaitFor(wait, outcome is null ? WaitEnds.StepEnded : WaitEnds.AnsweredOnCodeHost);
    }

    ApplyResult ProposeOutside(PatchProposed input)
    {
        var patch = input.Patch with { ProposedBy = input.By };
        var proposer = input.By.StepId is { } id ? run.StepById(id) : null;
        var result = patches.Propose(patch, proposer, mayTouchProtected: input.MayTouchProtected);
        if (result.Status == PatchStatus.Applied)
            Resume(patch, proposer?.Id ?? "");
        return new ApplyResult(true, [], result);
    }

    ApplyResult PatchDecision(PatchAnswered answer)
    {
        var wait = run.State.Waits.FirstOrDefault(w => w.Id == answer.WaitId && w.Kind == WaitKind.PatchApproval);
        if (wait is { LibraryItem: { } item })
        {
            // An agent's library override (docs/05 section 6): approved, the shell carries it out with the approver as the actor.
            waits.RemoveWait(wait, WaitEnds.Answered);
            run.Trace(answer.Approve ? "library_override_approved" : "library_override_rejected", wait.StepId, $"{item} by {answer.Actor}");
            if (answer.Approve)
                run.Outbox.Add(new OverrideLibrary(wait.Id, item, wait.LibraryContent ?? "", answer.Actor, $"approved proposal of {wait.StepId}"));
            return ApplyResult.Ok;
        }

        if (wait?.Patch is not { } patch)
            return ApplyResult.Refused($"no patch approval is open as {answer.WaitId}");
        waits.RemoveWait(wait, WaitEnds.Answered);
        if (!answer.Approve)
        {
            run.Trace("patch_rejected", wait.StepId, "a person rejected it");
            // A child's patch leaves its run.child step running; a step's own patch lets the step route on.
            if (!wait.FromChild && run.StepById(wait.StepId) is { } step)
                Route(step, run.State.Steps[step.Id].Current?.Outcome ?? "");
            return new ApplyResult(true, [], new PatchResult(PatchStatus.Rejected, []));
        }

        var result = patches.Propose(patch, wait.FromChild ? null : run.StepById(wait.StepId), approved: true, fromChild: wait.FromChild);
        if (wait.FromChild)
        {
            if (result.Status == PatchStatus.Applied && patch.ResumeAt is { } at && run.FindIn(at) is { } resume)
                run.State.Pending.Add(new Entry(resume, false));
        }
        else if (result.Status == PatchStatus.Applied)
            Resume(patch, wait.StepId);
        else if (run.StepById(wait.StepId) is { } proposer)
            Route(proposer, run.State.Steps[proposer.Id].Current?.Outcome ?? "");
        return new ApplyResult(true, [], result);
    }

    /// <summary>
    /// A patch a child run sent (docs/03 section 9.4). The child checked its step's authority over the parent's
    /// plan (<c>planning.targets</c>); here it takes the path of any agent patch, may omit <c>resume_at</c> (the
    /// parent continues where it was, check 26), and a rejection is recorded. The run.child step keeps running:
    /// the child's branch counts towards a join only when the child ends.
    /// </summary>
    ApplyResult ProposeFromChild(ChildPatchProposed input)
    {
        if (run.StepById(input.ChildStepId) is not { Descriptor.Handling: ActionHandling.ChildRun })
            return ApplyResult.Refused($"{input.ChildStepId} is not a run.child step of plan revision {run.State.Revision}");
        var patch = input.Patch with { ProposedBy = new Proposer("agent", input.ProposerStepId) };
        var result = patches.Propose(patch, null, fromChild: true, childStepId: input.ChildStepId);
        if (result.Status == PatchStatus.Applied && patch.ResumeAt is { } at && run.FindIn(at) is { } resume)
            run.State.Pending.Add(new Entry(resume, false));
        return new ApplyResult(true, [], result);
    }

    void Resume(PatchDocument patch, string proposerId)
    {
        if (patch.ResumeAt is { } at && run.FindIn(at) is { } step)
        {
            if (patches.ReExpanded(patch, step) is { } container)
                FinishJoin(container, joins.ResumeUnfinished(container, "expanded again"));
            else
                run.State.Pending.Add(new Entry(step, false));
        }
        else if (proposerId.Length > 0 && run.StepById(proposerId) is { } proposer)
            Route(proposer, run.State.Steps[proposer.Id].Current?.Outcome ?? "");
    }

    /// <summary>Every child run this run started, running or ended: one per execution of each <c>run.child</c> step (LOG 215).</summary>
    public IReadOnlyList<string> ChildrenStarted() =>
        run.State.Steps.Where(kv => run.StepById(kv.Key)?.Descriptor?.Handling == ActionHandling.ChildRun).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .SelectMany(kv => Enumerable.Range(1, kv.Value.Executions).Select(n => $"{run.Info.Id}.{kv.Key}.{n}")).ToList();

    ApplyResult StartedChild(ChildStarted c)
    {
        run.State.Children.Add(new ChildRun(c.StepId, c.Execution, c.WorkflowId));
        run.Trace("child_started", c.StepId, c.WorkflowId);
        return ApplyResult.Ok;
    }

    /// <summary>
    /// A child has ended: it is no longer running, and its step completes with the outcome of the child's status if it still
    /// runs the execution that started the child. An end the step's contract refuses stops the step for a person.
    /// </summary>
    ApplyResult EndedChild(ChildEnded e)
    {
        var at = run.State.Children.FindLastIndex(c => c.WorkflowId == e.WorkflowId);
        if (at < 0)
            return ApplyResult.Refused($"{e.WorkflowId} is not a running child of this run");
        var child = run.State.Children[at];
        run.State.Children.RemoveAt(at);
        if (!position.IsCurrent(child.StepId, child.Execution))
            return ApplyResult.Ok;
        if (Apply(new StepCompleted(child.StepId, ChildOutcome(e.Status), Artifacts: e.Artifacts)) is { Accepted: false } refused)
            Apply(new StepCannotAnswer(child.StepId, "the child's end could not be applied: " + string.Join("; ", refused.Errors)));
        return ApplyResult.Ok;
    }

    /// <summary>A <c>run.child</c> step's outcome from the child's run status (docs/03 section 9.3).</summary>
    public static string ChildOutcome(RunStatus status) => status switch
    {
        RunStatus.Completed => "completed",
        RunStatus.Partial => "partial",
        RunStatus.Rejected => "rejected",
        _ => "failed",
    };
}
