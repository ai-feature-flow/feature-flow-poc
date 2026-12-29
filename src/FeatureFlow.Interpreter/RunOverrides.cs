using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// A person's run-time overrides as the core applies them: breakpoints, skips, attempt grants, role changes and mid-run library
/// overrides, and an agent's proposed library override. The API authorised the key and named the actor; the core refuses what it
/// alone can judge: protected content without the variant, a grant beyond the hard ceiling, and anything that relaxes a safety
/// floor.
/// </summary>
internal sealed class RunOverrides(RunData run, Waits waits, RunPosition position, ProtectedSteps protectedSteps, PlanPatches patches)
{
    /// <summary>The library content types a mid-run override may replace: what steps resolve, never the plan's structure or a role.</summary>
    public static readonly IReadOnlyList<string> OverridableTypes = ["tasks", "prompts", "skills", "artifact_types"];

    /// <summary>Why a steering input would be refused now, or null: the check <see cref="RouteOverride"/> makes of an override's input.</summary>
    public Refused? SteeringCheck(RunInput input) => EndedError ?? SteeringError(input);

    /// <summary>Why an ended run takes no steering, or null while it runs.</summary>
    Refused? EndedError => run.State.Status != RunStatus.Running ? $"the run has ended ({run.State.Status.Name()})" : null;

    // ---- What a person may do at each step now ---------------------------------------------------------

    /// <summary>The override keys a person uses on a step, which <see cref="Steering"/> answers for.</summary>
    public static readonly IReadOnlyList<string> StepKeys =
        [Overrides.Breakpoint, Overrides.Skip, Overrides.GrantAttempts, Overrides.GoTo, Overrides.Replan, Overrides.Amend, Overrides.ChangeRole,
            Overrides.Instruct];

    /// <summary>
    /// Which of <see cref="StepKeys"/> the run would refuse now at each step, and why, for a caller holding
    /// <paramref name="variants"/>. The answers are those of the checks an override meets, each asked with arguments that are
    /// acceptable in themselves. What the person has only to confirm is not refused. Changes no state.
    /// </summary>
    public RunSteering Steering(IReadOnlyList<string> variants)
    {
        if (EndedError is { } ended)
            return new(ended.Error, []);
        const string given = "given when it is made";
        return new(null, run.Plan.AllSteps.Select(step =>
        {
            var outcomes = SkipOutcomes(step);
            Refused? Check(string key) => key switch
            {
                Overrides.Breakpoint => BreakpointError(new(step.Id, !run.State.Breakpoints.Contains(step.Id), "")),
                Overrides.Skip => SkipError(new(step.Id, outcomes.FirstOrDefault() ?? "", "", given, variants.Contains(Overrides.SkipProtected))),
                Overrides.GrantAttempts => GrantError(step.Id, 1, variants.Contains(Overrides.GrantAttemptsBeyond), given),
                Overrides.GoTo => TargetError(step.Id, replan: false),
                Overrides.Replan => TargetError(step.Id, replan: true),
                Overrides.Amend => ProtectedSteps.InsideProtected(run.Plan, step) && !variants.Contains(Overrides.AmendProtected)
                    ? PlanPatches.NeedsAmendProtected(PlanPatches.TouchesProtected("set", step))
                    : null,
                Overrides.ChangeRole => RoleStepError(step) ?? position.BusyError("replace", step.Id, null),
                Overrides.Instruct => InstructError(new(step.Id, given, "", variants.Contains(Overrides.InstructProtected))),
                _ => throw new InvalidOperationException($"{key} is not used on a step"),
            };
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in StepKeys)
                if (Check(key) is { Confirm: null } no)
                    refused[key] = no.Error;
            return new StepSteering(step.Id, refused, outcomes);
        }).ToList());
    }

    // ---- The override update ------------------------------------------------------

    /// <summary>The keys the <c>override</c> update carries out: answers keep the <c>answer</c> update.</summary>
    static readonly IReadOnlyList<string> UpdateKeys =
        [Overrides.Breakpoint, Overrides.Skip, Overrides.Amend, Overrides.ChangeRole, Overrides.GrantAttempts, Overrides.OverrideLibrary, Overrides.Abort,
         Overrides.GoTo, Overrides.Replan, Overrides.Instruct, Overrides.RaiseWorkItems];

    /// <summary>The most a person's instructions for a step may be, in UTF-8 bytes; the API refuses more as it does a long reason.</summary>
    public const int MaxInstructionBytes = 4096;

    /// <summary>
    /// Where an override goes, without changing anything: a duplicate of the one applied with its id (with its first result),
    /// refused with the reason, the input to apply, or a library override whose content the shell stores first. The update
    /// validator calls this alone; <see cref="RunCore.Override"/> routes the same way, so the two cannot disagree.
    /// </summary>
    public AnswerRoute RouteOverride(OverrideArgs o)
    {
        if (run.State.Overrides.FirstOrDefault(a => a.Id == o.OverrideId) is { } previous)
            return previous.Key == o.Key
                ? new Duplicate(previous.Result)
                : new Refused($"conflict: override {o.OverrideId} was already applied as {previous.Key}");
        if (OverrideError(o) is { } error)
            return error;
        return o.Key switch
        {
            Overrides.OverrideLibrary => new StoresLibrary(o.Change["item"], o.Change["with"]),
            Overrides.Abort => new Applies(new RunAborted($"{o.Reason} (by {o.Actor})")),
            _ => new Applies(SteeringInput(o)!),
        };
    }

    /// <summary>Why an override would be refused now, or null: its key and arguments, then the core's own check.</summary>
    Refused? OverrideError(OverrideArgs o)
    {
        if (!UpdateKeys.Contains(o.Key))
            return Overrides.IsKey(o.Key)
                ? $"{o.Key} is not delivered as an override: answers, recoveries and answers to agents go through the answer update"
                : $"'{o.Key}' is not a run-time override key";
        if (EndedError is { } ended)
            return ended;
        string? Missing(params string[] names) => names.FirstOrDefault(n => !o.Change.TryGetValue(n, out var v) || string.IsNullOrWhiteSpace(v)) is { } name
            ? $"{o.Key} needs change.{name}"
            : null;
        switch (o.Key)
        {
            case Overrides.Breakpoint or Overrides.Skip or Overrides.ChangeRole or Overrides.GoTo or Overrides.Replan or Overrides.Instruct
                when o.StepId is null:
                return $"{o.Key} needs a step";
            case Overrides.GoTo or Overrides.Replan when o.Change.ContainsKey("clean_up") && Bool(o.Change, "clean_up") is null:
                return $"{o.Key}'s change.clean_up is true or false";
            case Overrides.Instruct when Missing("text") is { } missing:
                return missing;
            case Overrides.Instruct when System.Text.Encoding.UTF8.GetByteCount(o.Change["text"]) > MaxInstructionBytes:
                return $"instruct's change.text is at most {MaxInstructionBytes} bytes";
            case Overrides.Skip when Missing("outcome") is { } missing:
                return missing;
            case Overrides.ChangeRole when Missing("role") is { } missing:
                return missing;
            case Overrides.Amend when Missing("patch") is { } missing:
                return missing;
            case Overrides.GrantAttempts when !long.TryParse(o.Change.GetValueOrDefault("attempts"), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _):
                return "grant_attempts needs change.attempts, a whole number";
            case Overrides.RaiseWorkItems when WorkItems.More(o.Change) is null:
                return "raise_work_items needs change.work_items, how many more descendant runs to allow: a positive whole number";
            case Overrides.Breakpoint when o.Change.ContainsKey("set") && Bool(o.Change, "set") is null:
                return "breakpoint's change.set is true or false";
            case Overrides.OverrideLibrary:
                if (Missing("item", "with") is { } absent)
                    return absent;
                if (LibraryItemError(o.Change["item"]) is { } itemError)
                    return itemError;
                return ProtectedTouched(o) is { Count: > 0 } guarded && !Holds(o, Overrides.OverrideLibraryProtected)
                    ? $"{string.Join(", ", guarded)} may resolve {o.Change["item"]}: overriding it needs {Overrides.OverrideLibraryProtected}"
                    : null;
            case Overrides.Abort:
                return null;
        }

        if (o.Key == Overrides.Amend)
            return PlanPatches.ReadPatch(o.Change["patch"], out var d) is not { } patch
                ? "the patch does not read: " + string.Join("; ", d.Where(x => x.Blocks).Select(x => x.Message))
                : patch.ResumeAt is not null
                    ? "an amend changes the plan, not where the run is: omit resume_at, then answer a breakpoint or intervention with go_to"
                    : null;
        return SteeringCheck(SteeringInput(o)!);
    }

    /// <summary>The core input an override stands for; the actor is the authenticated one the API named.</summary>
    static RunInput? SteeringInput(OverrideArgs o) => o.Key switch
    {
        Overrides.Breakpoint => new BreakpointSet(o.StepId!, Bool(o.Change, "set") ?? true, o.Actor),
        Overrides.Skip => new StepSkipped(o.StepId!, o.Change["outcome"], o.Actor, o.Reason, Holds(o, Overrides.SkipProtected), Impact.Of(o.Change)),
        Overrides.GrantAttempts => new AttemptsGranted(o.StepId, long.Parse(o.Change["attempts"], System.Globalization.CultureInfo.InvariantCulture),
            Holds(o, Overrides.GrantAttemptsBeyond), o.Actor, o.Reason),
        Overrides.RaiseWorkItems => new WorkItemsRaised(WorkItems.More(o.Change)!.Value, o.Actor),
        Overrides.ChangeRole => new RoleChanged(o.StepId!, o.Change["role"], o.Actor, o.Reason),
        Overrides.Amend when PlanPatches.ReadPatch(o.Change["patch"], out _) is { } patch =>
            new PatchProposed(
                patch with { Reason = $"amend {RunData.By(o.Actor, o.Reason)}" }, new Proposer("human", null), Holds(o, Overrides.AmendProtected)),
        Overrides.GoTo or Overrides.Replan =>
            new RunMoved(o.StepId!, Bool(o.Change, "clean_up") ?? false, o.Key == Overrides.Replan, o.Actor, o.Reason, Impact.Of(o.Change)),
        Overrides.Instruct => new StepInstructed(o.StepId!, o.Change["text"], o.Actor, Holds(o, Overrides.InstructProtected)),
        _ => null,
    };

    static bool Holds(OverrideArgs o, string variant) => o.Variants?.Contains(variant) == true;

    public static bool? Bool(IReadOnlyDictionary<string, string> change, string name) => change.GetValueOrDefault(name) switch
    {
        "true" => true,
        "false" => false,
        _ => null,
    };

    /// <summary>Why a steering input would be refused now, or null; the update validator's check as well as the handler's.</summary>
    public Refused? SteeringError(RunInput input) => input switch
    {
        BreakpointSet b => BreakpointError(b),
        StepSkipped s => SkipError(s),
        AttemptsGranted g => GrantError(g.StepId, g.Attempts, g.BeyondHardCeiling, g.Reason),
        RoleChanged r => RoleError(r),
        LibraryOverridden o => LibraryOverrideError(o.Entry.Item, o.Libraries),
        LibraryOverrideProposed p => run.StepById(p.StepId) is not { } proposer ? $"{p.StepId} is not a step of plan revision {run.State.Revision}"
            : proposer.Agent?.Planning is null ? $"{p.StepId} has no planning authority, so it may not propose a library override"
            : p.Content is null ? "a library override proposal needs with, the new content"
            : LibraryItemError(p.Item),
        RunMoved m => MoveError(m, position.Stopping()),
        StepInstructed s => InstructError(s),
        _ => null,
    };

    public ApplyResult Steer(RunInput input)
    {
        if (SteeringError(input) is { } error)
            return ApplyResult.Refused(error.Error);
        switch (input)
        {
            case BreakpointSet b:
                if (b.Set ? run.State.Breakpoints.Add(b.StepId) : run.State.Breakpoints.Remove(b.StepId))
                    run.Trace(b.Set ? "breakpoint_set" : "breakpoint_cleared", b.StepId, $"by {b.Actor}");
                return ApplyResult.Ok;
            case StepSkipped s:
                Skip(s);
                return ApplyResult.Ok;
            case AttemptsGranted g:
                Grant(g.StepId, g.Attempts);
                run.Trace("attempts_granted", g.StepId ?? "", $"{g.Attempts} attempt(s){(g.StepId is null ? " to the run ceiling" : "")} by {g.Actor}");
                return ApplyResult.Ok;
            case WorkItemsRaised w:
                run.Trace("work_items_raised", "", $"{w.More} more descendant run(s) by {w.Actor}");
                return ApplyResult.Ok;
            case RoleChanged r:
                return ChangeRole(r);
            case LibraryOverridden o:
                run.Libraries = o.Libraries;
                run.State.LibraryOverrides.Add(o.Entry);
                run.Trace("library_overridden", "",
                    $"{o.Entry.Item} ({o.Entry.Path}) {o.Entry.OldHash} -> {o.Entry.NewHash} {RunData.By(o.Entry.Actor, o.Entry.Reason)}"
                    + (o.Entry.InFlight.Count > 0 ? $"; in flight, keeping theirs: {string.Join(", ", o.Entry.InFlight)}" : "")
                    + (o.Entry.ProtectedSteps.Count > 0 ? $"; protected steps affected: {string.Join(", ", o.Entry.ProtectedSteps)}" : ""));
                return ApplyResult.Ok;
            case LibraryOverrideProposed p:
                var wait = waits.AddWait(new OpenWait(waits.NewWaitId("patch_approval"), WaitKind.PatchApproval, p.StepId, null,
                    $"{p.StepId} proposes a library override of {p.Item}; a person decides"
                    + (ProtectedResolving(p.Item) is { Count: > 0 } guarded ? $"; protected steps resolve it: {string.Join(", ", guarded)}" : ""))
                {
                    LibraryItem = p.Item,
                    LibraryContent = p.Content,
                });
                run.Trace("library_override_proposed", p.StepId, $"{p.Item}, {wait.Id}");
                return ApplyResult.Ok;
            case RunMoved m:
                Move(m);
                return ApplyResult.Ok;
            case StepInstructed s:
                run.AddContext(ContextKinds.Instruction, s.StepId, run.Executions(s.StepId), $"from {s.Actor}: {s.Text.Trim()}");
                return ApplyResult.Ok;
            default:
                return ApplyResult.Refused($"unknown input {input.GetType().Name}");
        }
    }

    // ---- Go to and re-plan on a live run ----------------------------------------------------------

    /// <summary>
    /// The recovery answers' checks (<see cref="Answers.RecoveryError"/>), for a run that may be doing anything: the target is in
    /// the plan, re-plan's has planning authority, <c>clean_up</c> does not aim at a decision, and the person confirmed the steps
    /// it cancels (<paramref name="stopping"/>) and the protected steps left unrun by moving every position to the target. A
    /// target inside a parallel or chain is entered only when every container round it has decided its join, so that its branch
    /// runs again as a recovery's go to does (<see cref="Joins.Reopen"/>).
    /// </summary>
    public Refused? MoveError(RunMoved m, IReadOnlyList<string> stopping)
    {
        if (TargetError(m.StepId, m.Replan) is { } error)
            return error;
        var target = run.FindIn(m.StepId)!;
        var how = m.Replan ? "re-plan" : "go to";
        if (m.CleanUp && run.StepById(target)!.Form == StepForm.Decision)
            return $"{how}: {target} is a decision, which touches no repository; clean_up resets to where a step started, so go to the step after it";
        return Unconfirmed(m.Replan ? $"re-plan from {target}" : $"go to {target}",
            new([.. protectedSteps.Bypassed(position.Positions(), target)], stopping), m.Confirmed, m.Reason);
    }

    /// <summary>
    /// Why the run cannot be moved to a step now, whatever the person confirms, or null: <see cref="MoveError"/>'s checks of the
    /// target alone.
    /// </summary>
    string? TargetError(string stepId, bool replan)
    {
        var how = replan ? "re-plan" : "go to";
        if (run.FindIn(stepId) is not { } target)
            return $"{how}: '{stepId}' is not a step of plan revision {run.State.Revision}";
        var step = run.StepById(target)!;
        if (replan && step.Agent?.Planning is null)
            return $"re-plan: {target} is not an agent step with planning authority";
        for (var lane = step.Lane; lane.Length > 0;)
        {
            var owner = lane[..lane.LastIndexOf('#')];
            if (!run.State.Containers.TryGetValue(owner, out var container) || container.Active)
                return $"{how}: {target} is in a branch of {owner}, which is running its branches or has not started them; go to {owner} to run them all";
            lane = run.StepById(owner)?.Lane ?? "";
        }

        return null;
    }

    /// <summary>
    /// Moves the run (<see cref="RunPosition.MoveTo"/>); an agent target is told who sent it there and why, as a retry cause.
    /// Returns what it skipped and stopped.
    /// </summary>
    public (List<string> Skipped, List<string> Stopped) Move(RunMoved m)
    {
        var target = run.FindIn(m.StepId)!;
        var skipped = protectedSteps.PassOver(position.Positions(), target, m.Confirmed?.Skips);
        if (run.StepById(target) is { Form: StepForm.Agent })
            run.AddContext(ContextKinds.RetryCause, target, run.Executions(target),
                $"{(m.Replan ? "re-plan" : "go to")} by {m.Actor} sent the run here{(string.IsNullOrWhiteSpace(m.Reason) ? "" : ": " + m.Reason.Trim())}");
        return (skipped, position.MoveTo(target, m.CleanUp));
    }

    // ---- A person's instructions for a step's next prompt ---------------------------------------------

    string? InstructError(StepInstructed s)
    {
        if (run.StepById(s.StepId) is not { } step)
            return $"{s.StepId} is not a step of plan revision {run.State.Revision}";
        if (step.Form != StepForm.Agent)
            return $"{s.StepId} is not an agent step; instructions go into an agent's next prompt";
        if (string.IsNullOrWhiteSpace(s.Text))
            return "instruct needs change.text";
        return ProtectedSteps.InsideProtected(run.Plan, step) && !s.MayTouchProtected
            ? $"{s.StepId} is protected: instructing it needs {Model.Overrides.InstructProtected}"
            : null;
    }

    // ---- Breakpoints ------------------------------------------------------------------------------

    string? BreakpointError(BreakpointSet b)
    {
        if (run.StepById(b.StepId) is null)
            return $"{b.StepId} is not a step of plan revision {run.State.Revision}";
        if (b.Set && (run.State.InFlight.Contains(b.StepId) || run.State.Pending.Any(e => e.StepId == b.StepId && e.Resumes)
                      || run.State.Waits.Any(w => w.StepId == b.StepId && w.Kind != WaitKind.PatchApproval)
                      || run.State.Containers.TryGetValue(b.StepId, out var container) && container.Active))
            return $"{b.StepId} is running or waiting; a breakpoint is set on a step before it starts";
        return null;
    }

    // ---- Skips ------------------------------------------------------------------------------------

    /// <summary>The outcomes a person may skip a step with: its own, but not running out of attempts, which only the engine finds.</summary>
    static List<string> SkipOutcomes(Step step) => step.Outcomes().Where(o => o.Name != Actions.AttemptsExhausted).Select(o => o.Name).ToList();

    Refused? SkipError(StepSkipped s)
    {
        if (run.StepById(s.StepId) is not { } step)
            return $"{s.StepId} is not a step of plan revision {run.State.Revision}";
        var outcomes = SkipOutcomes(step);
        if (!outcomes.Contains(s.Outcome))
            return $"{s.StepId}: '{s.Outcome}' is not an outcome of the step ({string.Join(", ", outcomes)})";
        if (ProtectedSteps.InsideProtected(run.Plan, step) && !s.MayTouchProtected)
            return $"{s.StepId} is protected: skipping it needs {Model.Overrides.SkipProtected}";
        var inside = protectedSteps.ProtectedInside(step);
        if (inside.Count > 0 && !s.MayTouchProtected)
            return $"{s.StepId} has protected steps inside it ({string.Join(", ", inside)}): skipping it needs {Model.Overrides.SkipProtected}";
        if (run.State.Containers.TryGetValue(s.StepId, out var container) && container.Active)
            return $"{s.StepId} has started its branches; skip the branches, or wait for its join";
        if (run.State.Waits.Any(w => w.StepId == s.StepId && w.Kind == WaitKind.PatchApproval && !w.FromChild && w.LibraryItem is null))
            return $"{s.StepId} has a patch awaiting approval; answer it first";
        return Unconfirmed($"skip {s.StepId}", new(inside, position.Running().Contains(s.StepId) ? [s.StepId] : []), s.Confirmed, s.Reason);
    }

    /// <summary>
    /// A running step is cancelled and skipped at once, as is one at a decision, breakpoint or intervention; otherwise it is skipped when the run next
    /// reaches it (<c>RunCore.Enter</c>).
    /// </summary>
    void Skip(StepSkipped s)
    {
        run.Trace(new TraceEntry("skip_set", s.StepId, $"{s.Outcome} {RunData.By(s.Actor, s.Reason)}") { Outcome = s.Outcome });
        run.State.Skips[s.StepId] = s.Outcome;
        var running = position.Running().Contains(s.StepId);
        if (running)
            position.Stop(s.StepId);
        var closing = run.State.Waits.Where(w => w.StepId == s.StepId && w.Kind is WaitKind.Gate or WaitKind.Breakpoint or WaitKind.Intervention).ToList();
        if (closing.Count == 0 && !running)
            return;
        foreach (var wait in closing)
            waits.CloseWaitFor(wait, WaitEnds.Withdrawn);
        run.State.Pending.Add(new Entry(s.StepId, false));
    }

    // ---- Attempt grants: the override and the recovery action share one mechanism ------------------

    /// <summary>
    /// Why a grant would be refused, or null. Beyond the hard ceiling it needs <paramref name="beyond"/> (an administrator,
    /// <c>grant_attempts_beyond</c>) and the person's reason, its audit trail; only the core knows the ceilings,
    /// so this rule is the core's, where every other reason rule is the API's.
    /// </summary>
    public string? GrantError(string? stepId, long attempts, bool beyond, string? reason)
    {
        if (attempts <= 0)
            return "grant attempts needs a positive number of attempts";
        Step? step = null;
        if (stepId is not null && (step = run.StepById(stepId)) is null)
            return $"{stepId} is not a step of plan revision {run.State.Revision}";
        if (step is { ConsumesAttempts: false })
            return $"{stepId} uses no attempts";
        string? over = null;
        if (step is not null)
        {
            var allowance = run.Allowance(step) + (run.State.Steps.GetValueOrDefault(step.Id)?.AttemptsGranted ?? 0) + attempts;
            if (run.Options.HardStepCeiling is { } hardStep && allowance > hardStep)
                over = $"granting {attempts} would give {step.Id} {allowance} attempts, above the hard ceiling of {hardStep}";
        }

        var ceiling = run.Options.RunCeiling + run.State.RunCeilingGranted + attempts;
        if (over is null && run.Options.HardRunCeiling is { } hardRun && ceiling > hardRun)
            over = $"granting {attempts} would raise the run ceiling to {ceiling}, above the hard ceiling of {hardRun}";
        if (over is null)
            return null;
        if (!beyond)
            return $"{over}; an administrator may grant beyond it ({Model.Overrides.GrantAttemptsBeyond})";
        return string.IsNullOrWhiteSpace(reason) ? $"{over}; a grant beyond the hard ceiling needs a reason, its audit trail" : null;
    }

    public void Grant(string? stepId, long attempts)
    {
        if (stepId is not null)
            run.Record(stepId).AttemptsGranted += attempts;
        run.State.RunCeilingGranted += attempts;
    }

    // ---- Role changes: a person's patch ------------------------------------------------------------

    string? RoleError(RoleChanged r)
    {
        if (run.StepById(r.StepId) is not { } step)
            return $"{r.StepId} is not a step of plan revision {run.State.Revision}";
        if (RoleStepError(step) is { } error)
            return error;
        if (LibraryReference.TryParse(r.Role) is not { Type: "roles" })
            return $"'{r.Role}' is not a role reference, such as std:roles/implementer";
        return step.Agent?.Role?.Text == r.Role ? $"{r.StepId} already has role {r.Role}" : null;
    }

    static string? RoleStepError(Step step) =>
        step.Agent is null || step.Source is null ? $"{step.Id} is not an agent step; only an agent step has a role" : null;

    ApplyResult ChangeRole(RoleChanged r)
    {
        var step = run.StepById(r.StepId)!;
        var source = step.Source!;
        var agent = (YMap)source["agent"]!;
        var changed = With(source, "agent", With(agent, "role", new YScalar(r.Role, true, agent.Location)));
        var patch = new PatchDocument(run.Info.Id, new Proposer("human", null), $"change_role {RunData.By(r.Actor, r.Reason)}", run.State.Revision, null,
            [new PatchOp("replace", step.Id, source.Location, Step: changed)], source.Location);
        var result = patches.Propose(patch, null, roleChange: true);
        if (result.Status != PatchStatus.Applied)
            return new ApplyResult(false, result.Diagnostics.Where(d => d.Blocks).Select(d => $"check {d.Check}: {d.Message}").ToList(), result);
        run.Trace("role_changed", step.Id, $"{step.Agent!.Role?.Text ?? "none"} -> {r.Role} {RunData.By(r.Actor, r.Reason)}");
        return new ApplyResult(true, [], result);
    }

    static YMap With(YMap map, string key, YNode value)
    {
        var entries = map.Entries.Select(e => e.Key.Text == key ? new KeyValuePair<YScalar, YNode>(e.Key, value) : e).ToList();
        if (entries.All(e => e.Key.Text != key))
            entries.Add(new(new YScalar(key, true, map.Location), value));
        return new YMap(entries, map.Location);
    }

    // ---- Library overrides ------------------------------------------------------------------------

    /// <summary>Whether <paramref name="item"/> is content a mid-run override may replace, and the run's libraries hold it.</summary>
    public string? LibraryItemError(string item)
    {
        if (LibraryReference.TryParse(item) is not { } reference)
            return LibraryReference.ConstraintRefusal(item) ?? $"'{item}' is not a library reference, such as std:tasks/implement_ticket";
        if (!OverridableTypes.Contains(reference.Type))
            return $"{item}: a library override replaces {string.Join(", ", OverridableTypes)}, not {reference.Type}; "
                + "the plan changes by amend, a role by change_role";
        if (run.Libraries?.Resolve(reference) is not { } library || library.PathOf(reference.Type, reference.Name) is null)
            return $"{item} is not in the run's libraries";
        if (reference.Type == "artifact_types" && library.ArtifactType(reference.Name)?.Evidence == true)
            return $"{item} is an evidence type, which only engine actions produce; it is not overridden mid-run";
        return null;
    }

    string? LibraryOverrideError(string item, Library.LibrarySet next)
    {
        if (LibraryItemError(item) is { } error)
            return error;
        var reference = LibraryReference.TryParse(item)!;
        return reference.Type == "artifact_types" && next.Resolve(reference)?.ArtifactType(reference.Name)?.Evidence == true
            ? $"{item}: the override would make it an evidence type, which only engine actions produce"
            : null;
    }

    /// <summary>The library file an item is in, for the shell's lock entry.</summary>
    public (string Library, string Path)? LibraryFile(string item) =>
        LibraryReference.TryParse(item) is { } reference && run.Libraries?.Resolve(reference) is { } library
            && library.PathOf(reference.Type, reference.Name) is { } path
            ? (library.Name, path)
            : null;

    /// <summary>
    /// The protected steps that resolve <paramref name="item"/>: an agent step's task or skill, an
    /// input naming it (a prompt), or an artifact type it produces or consumes. Overriding it needs
    /// <c>override_library_protected</c>.
    /// </summary>
    public IReadOnlyList<string> ProtectedResolving(string item)
    {
        if (LibraryReference.TryParse(item) is not { } reference)
            return [];
        bool Is(ItemRef? r) => r?.Reference == reference;
        bool Names(YNode? node) => node switch
        {
            YScalar s => LibraryReference.TryParse(s.Text) == reference,
            YMap m => m.Entries.Any(e => Names(e.Value)),
            YSeq q => q.Items.Any(Names),
            _ => false,
        };
        return run.Plan.AllSteps
            .Where(s => s.Protected && (Is(s.Agent?.Task) || s.Agent?.Skills.Any(Is) == true || Names(s.With)
                                        || s.Produces.Any(p => Is(p.Type)) || s.Consumes.Any(c => Is(c.Type))))
            .Select(s => s.Id).Distinct().ToList();
    }

    /// <summary>
    /// The protected content an override touches, for its reply and record, so a reader sees the <c>_protected</c> variant was
    /// needed: a protected step skipped or given another role, the protected steps inside a skipped parallel or chain, or the
    /// protected steps that resolve an overridden library item.
    /// A run that starts children, or may once <c>plan.expand</c> adds them, passes a library override down, where protected
    /// steps it cannot see may resolve it.
    /// </summary>
    public IReadOnlyList<string> ProtectedTouched(OverrideArgs o) => o.Key switch
    {
        Overrides.Skip or Overrides.ChangeRole or Overrides.Instruct
            when o.StepId is not null && run.StepById(o.StepId) is { } step && ProtectedSteps.InsideProtected(run.Plan, step) => [o.StepId],
        Overrides.Skip when o.StepId is not null && run.StepById(o.StepId) is { } step => protectedSteps.ProtectedInside(step),
        Overrides.OverrideLibrary when o.Change.GetValueOrDefault("item") is { } item => ProtectedResolving(item)
            .Concat(run.Plan.AllSteps.Any(x => x.Descriptor?.Handling is ActionHandling.ChildRun or ActionHandling.Expand) ? ["its child runs"] : []).ToList(),
        _ => [],
    };

    /// <summary>
    /// Why an action that would leave protected steps unrun or cancel work is refused, or null: the person has not confirmed
    /// all of its <paramref name="impact"/>, or gave no reason. The impact is worked out now, so if the run has moved on since
    /// the person was asked, they are asked again rather than the action doing more than they confirmed.
    /// </summary>
    public static Refused? Unconfirmed(string action, Impact impact, Impact? confirmed, string? reason)
    {
        if (impact.Skips.Count == 0 && impact.Cancels.Count == 0)
            return null;
        var (skips, cancels) = (string.Join(", ", impact.Skips), string.Join(", ", impact.Cancels));
        string Both(string skipping, string cancelling) =>
            string.Join(" and ", new[] { skips.Length > 0 ? skipping : "", cancels.Length > 0 ? cancelling : "" }.Where(x => x.Length > 0));
        var does = $"{action} would {Both($"leave protected step{(impact.Skips.Count > 1 ? "s" : "")} {skips} unrun", $"cancel {cancels}")}";
        if (impact.Skips.Except(confirmed?.Skips ?? []).Any() || impact.Cancels.Except(confirmed?.Cancels ?? []).Any())
            return new Refused($"{does}: confirm it with {Both($"skips={skips} (needs {Model.Overrides.SkipProtected})", $"cancels={cancels}")}", impact);
        return string.IsNullOrWhiteSpace(reason) ? new Refused($"{does}: it needs a reason", impact) : null;
    }
}
