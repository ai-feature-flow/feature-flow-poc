using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The one path every patch takes (docs/03 section 10): checks 25 to 30 of docs/09 section 2, with checks 3
/// and 17 on the plan as it will be after the patch. The patched plan is the template loaded again with every
/// applied patch, so it gets defaults, routing and the load checks exactly as a written plan does.
/// </summary>
internal sealed class PlanPatches(RunData run, RunPosition position, ProtectedSteps protectedSteps, Waits waits)
{
    /// <summary>
    /// The parallel a <c>plan.expand</c> patch expanded again, when an earlier expansion filled it and it has run (docs/03
    /// section 10.4), else null: a first expansion resumes at its target as any patch does.
    /// </summary>
    public Step? ReExpanded(PatchDocument patch, string resumeAt)
    {
        if (patch.ProposedBy is not { Type: "engine", StepId: { } by } || run.StepById(by)?.Descriptor?.Handling != ActionHandling.Expand
            || run.StepById(resumeAt) is not { Container: not null, Form: not StepForm.Chain } container || !run.State.Containers.ContainsKey(container.Id))
            return null;
        var earlier = run.State.Patches.Take(run.State.Patches.Count - 1).Where(p => p.ProposedBy.Type == "engine").SelectMany(p => p.Changes);
        return earlier.Any(op => op.Op == "add_branch" && op.Target == container.Id) ? container : null;
    }

    /// <summary>
    /// The one path every patch takes. A person's patch (<c>amend</c>) is not bound by F3 but touches protected content only
    /// when <paramref name="mayTouchProtected"/>, may omit <c>resume_at</c> (the run continues where it was), and changes a
    /// role only as <c>change_role</c> (<paramref name="roleChange"/>).
    /// </summary>
    public PatchResult Propose(PatchDocument patch, Step? proposer, bool approved = false, bool fromChild = false, string? childStepId = null,
        bool mayTouchProtected = true, bool roleChange = false)
    {
        var (d, next, reasons) = CheckPatch(patch, proposer, approved, fromChild, mayTouchProtected, roleChange);
        if (d.HasErrors)
            return Reject(patch, d);

        if (reasons.Count > 0)
        {
            foreach (var reason in reasons)
                d.Add(Checks.PatchProtected, reason, patch.Location, proposer?.Id);
            var waitStep = fromChild ? childStepId ?? "" : proposer?.Id ?? "";
            var wait = waits.AddWait(new OpenWait(waits.NewWaitId("patch_approval"), WaitKind.PatchApproval, waitStep, null, string.Join("; ", reasons), patch, fromChild) { NeedsApproval = reasons });
            run.Trace("patch_pending", waitStep, string.Join("; ", reasons));
            run.Outbox.Add(new RequestPatchApproval(wait.Id, patch));
            return new PatchResult(PatchStatus.Pending, d);
        }

        run.State.Patches.Add(patch);
        run.SetPlan(next!);
        foreach (var step in run.Plan.AllSteps)
            run.State.IdHistory.Add(step.Id);
        // The record says which changes no person was asked about, what allowed it and the agent's reason (docs/05 section 6).
        var unattended = patch.ProposedBy.Type == "agent" && !approved ? $", without a person ({AutonomousLevel}): {patch.Reason}" : "";
        run.Trace("patch_applied", proposer?.Id ?? childStepId ?? "", $"revision {run.State.Revision}, by {patch.ProposedBy.Type}{unattended}");
        return new PatchResult(PatchStatus.Applied, d);
    }

    /// <summary>
    /// The checks of <see cref="Propose"/> without its effects: the diagnostics (any error refuses the patch), the plan after
    /// it, and why a person must approve it (check 29; empty when it applies). Changes no state, so a preview calls it alone.
    /// </summary>
    public (DiagnosticBag Diagnostics, Plan? Next, IReadOnlyList<string> Pending) CheckPatch(PatchDocument patch, Step? proposer, bool approved = false,
        bool fromChild = false, bool mayTouchProtected = true, bool roleChange = false)
    {
        var human = patch.ProposedBy.Type == "human";
        var d = new DiagnosticBag();
        if (run.Libraries is not { } libraries || run.Template is not { } template)
        {
            d.Add(Checks.PatchLoadChecks, "this run has no template to load the patched plan from");
            return (d, null, []);
        }

        if (patch.BaseRevision != run.State.Revision)
            d.Add(Checks.PatchBaseRevision, $"base_revision {patch.BaseRevision} is not the current revision {run.State.Revision}; re-propose against it", patch.Location);
        if (!fromChild)
            CheckProposer(patch, proposer, d, roleChange);
        else
            CheckRoleUnchanged(patch, d);
        CheckRunning(patch, proposer, d);
        if (d.HasErrors)
            return (d, null, []);

        var loaded = new DiagnosticBag();
        var next = RunData.Load(libraries, template, run.Info, run.State.Patches.Append(patch).ToList(), loaded);
        foreach (var x in loaded.Where(x => x.Blocks))
        {
            switch (x.Check)
            {
                case Checks.DuplicateId or Checks.PlanSize or Checks.PatchLoadChecks:
                    d.AddRange([x]);
                    break;
                case Checks.EvidenceType or Checks.WriteAccess:
                    d.Add(Checks.PatchFloor, $"relaxes a safety floor (check {x.Check}, {Checks.Title(x.Check)}): {x.Message}", x.Location, x.StepId);
                    break;
                default:
                    d.Add(Checks.PatchLoadChecks, $"the patched plan fails check {x.Check} ({Checks.Title(x.Check)}): {x.Message}", x.Location, x.StepId);
                    break;
            }
        }

        if (next is not null)
        {
            var nextIds = next.AllSteps.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in nextIds.Where(id => run.StepById(id) is null && run.State.IdHistory.Contains(id)).Order(StringComparer.Ordinal))
                d.Add(Checks.DuplicateId, $"step id '{id}' was used earlier in this run for a different step", patch.Location, id);

            var nextById = next.AllSteps.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
            if (patch.ResumeAt is null)
            {
                if (!fromChild && !human)
                    d.Add(Checks.PatchResumeAt, "resume_at is required", patch.Location);
            }
            else if (RunData.FindIn(next, nextById, patch.ResumeAt) is null)
                d.Add(Checks.PatchResumeAt, $"resume_at '{patch.ResumeAt}' is not a step after the patch", patch.Location);
            CheckCeilings(next, d);
        }

        if (human && !mayTouchProtected && next is not null && ProtectedReasons(patch, next, null).ToList() is { Count: > 0 } guarded)
            foreach (var reason in guarded)
                d.Add(Checks.PatchProtected, NeedsAmendProtected(reason), patch.Location);

        if (d.HasErrors)
            return (d, next, []);

        var reasons = !approved && patch.ProposedBy.Type == "agent" ? PendingReasons(patch, proposer, next!, fromChild).ToList() : [];
        return (d, next, reasons);
    }

    PatchResult Reject(PatchDocument patch, DiagnosticBag d)
    {
        run.Trace("patch_rejected", patch.ProposedBy.StepId ?? "", string.Join("; ", d.Where(x => x.Blocks).Select(x => $"check {x.Check}: {x.Message}")));
        return new PatchResult(PatchStatus.Rejected, d);
    }

    /// <summary>Check 27: the proposer may use each operation; an agent never changes a role, and a person only by <c>change_role</c>.</summary>
    void CheckProposer(PatchDocument patch, Step? proposer, DiagnosticBag d, bool roleChange = false)
    {
        switch (patch.ProposedBy.Type)
        {
            case "human" when !roleChange:
                foreach (var op in patch.Changes.Where(o => o.Op == "replace"))
                    if (run.StepById(op.Target)?.Agent?.Role?.Text is { } held && RoleOf(op.Step) != held)
                        d.Add(Checks.PatchProposer, $"replace of {op.Target} changes its role from {held} to {RoleOf(op.Step) ?? "none"}; a person changes a role with change_role (docs/05 section 5)", op.Location);
                break;
            case "agent":
                if (proposer?.Agent?.Planning is not { } planning || !planning.Targets.Contains("self"))
                {
                    d.Add(Checks.PatchProposer, NoSelfAuthority(patch.ProposedBy.StepId ?? "the proposer"), patch.Location);
                    return;
                }

                foreach (var op in patch.Changes.Where(o => o.Op == "replace"))
                    if (run.StepById(op.Target)?.Agent?.Role?.Text is { } role && RoleOf(op.Step) != role)
                        d.Add(Checks.PatchProposer, $"replace of {op.Target} changes its role from {role} to {RoleOf(op.Step) ?? "none"}; an agent never changes a role (P8)", op.Location);
                break;
            case "engine":
                foreach (var op in patch.Changes.Where(o => o.Op is not ("add_branch" or "remove_branch" or "chain" or "insert")))
                    d.Add(Checks.PatchProposer, $"the engine only expands lists (add_branch, remove_branch, chain, insert), not {op.Op}", op.Location);
                break;
        }
    }

    public static string NoSelfAuthority(string stepId) => $"{stepId} has no planning authority over this run's plan (docs/04 section 6.1)";

    /// <summary>Check 27 for a patch whose authority was checked elsewhere (a child's): an agent never changes a role.</summary>
    void CheckRoleUnchanged(PatchDocument patch, DiagnosticBag d)
    {
        foreach (var op in patch.Changes.Where(o => o.Op == "replace"))
            if (run.StepById(op.Target)?.Agent?.Role?.Text is { } role && RoleOf(op.Step) != role)
                d.Add(Checks.PatchProposer, $"replace of {op.Target} changes its role from {role} to {RoleOf(op.Step) ?? "none"}; an agent never changes a role (P8)", op.Location);
    }

    static string? RoleOf(YMap? step) => (step?["agent"] as YMap)?["role"].ScalarText();

    /// <summary>Run-time rules on a patch: branches change only on a parallel that has not started; a running step stays.</summary>
    void CheckRunning(PatchDocument patch, Step? proposer, DiagnosticBag d)
    {
        foreach (var op in patch.Changes)
        {
            if (op.Op is "add_branch" or "remove_branch" && run.State.Containers.TryGetValue(op.Target, out var container) && container.Active)
                d.Add(Checks.PatchLoadChecks, $"{op.Op}: {op.Target} has started; branches change only before it starts (docs/03 section 10.2)", op.Location, op.Target);
            // The proposing step is ending as its patch is applied, so it does not count as running.
            if (op.Op is "remove" or "replace" && position.BusyError(op.Op, op.Target, proposer?.Id) is { } busy)
                d.Add(Checks.PatchLoadChecks, busy, op.Location, op.Target);
        }
    }

    /// <summary>
    /// Check 22 on a patch: the steps it adds or changes are held to the organisation's caps by the same function as at run
    /// start (<see cref="StepCaps"/>; LOG 78, F1). A breach a step already had is not the patch's: run start refused it.
    /// </summary>
    void CheckCeilings(Plan next, DiagnosticBag d)
    {
        var caps = run.Options.StepCaps;
        foreach (var step in next.AllSteps)
        {
            var before = run.StepById(step.Id);
            var had = before is null ? [] : caps.Breaches(before, run.Allowance(before)).ToHashSet(StringComparer.Ordinal);
            foreach (var breach in caps.Breaches(step, run.Allowance(step)).Where(b => !had.Contains(b)))
                d.Add(Checks.LockedCap, breach, step.Location, step.Id);
        }
    }

    /// <summary>
    /// Check 29: an agent's patch that touches protected content, adds or changes a step to use an unlisted role (F10) or a
    /// <c>run.child</c> to start a template not in the proposer's <c>planning.templates</c>, or changes a plan that agents may
    /// not change alone (<see cref="WhyApprove"/>). For a child's patch that is this run's plan, so this run's level decides.
    /// </summary>
    IEnumerable<string> PendingReasons(PatchDocument patch, Step? proposer, Plan next, bool fromChild)
    {
        foreach (var reason in ProtectedReasons(patch, next, proposer?.Id))
            yield return reason;
        foreach (var op in patch.Changes)
            if (RoleOf(op.Step) is { } role && run.Options.AllowedRoles is { } allowed
                && !allowed.Contains(LibraryReference.TryParse(role)?.Name ?? role))
                yield return $"{op.Op} uses role {role}, which is not in planning.allowed_roles";
        if (!fromChild)
            foreach (var reason in TemplateReasons(next, proposer?.Agent?.Planning?.Templates ?? []))
                yield return reason;
        foreach (var reason in WiderPlanning(next, fromChild ? null : proposer?.Agent?.Planning))
            yield return reason;

        if (WhyApprove() is { } why)
            yield return why;
    }

    /// <summary>
    /// Why a person approves every change an agent makes to this run's plan, or null when agents may change it alone (docs/05
    /// section 6): the run's level is not autonomous, or a person wrote the plan in an interactive session of this run.
    /// </summary>
    public string? WhyApprove() =>
        !Autonomous ? $"a person approves every change to a plan at level {Level}"
        : Submitted().FirstOrDefault() is { } session ? $"a person wrote this plan in an interactive session ({session.Id})"
        : null;

    /// <summary>
    /// The outcome a plan approval takes without a person, or null when a person answers it: <see cref="Step.UnattendedApproval"/>, at an
    /// autonomous level, unless it ratifies an artifact a person submitted in an interactive session of this run.
    /// </summary>
    public string? ApprovedUnattended(Step gate) =>
        gate.UnattendedApproval is { } outcome && Autonomous
        && !Submitted().Any(s => s.Decision!.Session!.Files.Any(f => gate.Ratifies[outcome].Contains(f.Name)))
            ? outcome
            : null;

    string Level => run.Plan.Document.Level ?? "run";

    bool Autonomous => run.Options.AutonomousLevels.Contains(Level);

    /// <summary>The setting that let agents plan alone, as the record names it.</summary>
    public string AutonomousLevel => $"policy.planning.levels.{Level} is autonomous";

    /// <summary>The decision steps whose interactive session a person has submitted in this run.</summary>
    IEnumerable<Step> Submitted() =>
        run.Plan.AllSteps.Where(s => s.Decision?.Session is not null && run.State.Steps.GetValueOrDefault(s.Id) is { LastSuccess: > 0 });

    /// <summary>
    /// The steps a patch adds, or whose <c>planning</c> it changes, that would hold more planning authority than the proposer's
    /// <paramref name="grant"/>: <c>targets</c> beyond its targets, or a <c>templates</c> entry outside its list (when it has one). A person decides, as for an unlisted role (F10): an agent does not widen
    /// its own authority. With no grant (a child's patch at its parent, which does not hold the child step's grant) any
    /// planning added or changed is held.
    /// </summary>
    IEnumerable<string> WiderPlanning(Plan next, PlanningSpec? grant)
    {
        static string Key(PlanningSpec p) => $"{string.Join(",", p.Targets)}|{string.Join(",", p.Templates.Select(t => t.Text))}";
        foreach (var step in next.AllSteps)
        {
            if (step.Agent?.Planning is not { } planning || run.StepById(step.Id)?.Agent?.Planning is { } was && Key(was) == Key(planning))
                continue;
            if (grant is null)
            {
                yield return $"{step.Id} gets planning authority; the parent does not hold the child step's grant to compare it with";
                continue;
            }

            if (planning.Targets.Except(grant.Targets).ToList() is { Count: > 0 } targets)
                yield return $"{step.Id} gets planning.targets {string.Join(", ", targets)}, beyond the proposer's";
            if (grant.Templates.Count > 0 && planning.Templates.Where(t => !grant.Templates.Any(g => g.Reference == t.Reference)).ToList() is { Count: > 0 } templates)
                yield return $"{step.Id} gets planning.templates {string.Join(", ", templates.Select(t => t.Text))}, outside the proposer's";
        }
    }

    /// <summary>
    /// The <c>run.child</c> steps a patch adds, or whose <c>template</c> it changes, that start a template not in
    /// <paramref name="granted"/> (the proposer's <c>planning.templates</c>): a person decides, as for an unlisted role (F10). A
    /// template that is not a literal reference is unlisted. A child's patch is not held to it: the parent does not hold the
    /// child step's grant, and consented to the child by starting its template (design note s4).
    /// </summary>
    IEnumerable<string> TemplateReasons(Plan next, IReadOnlyList<ItemRef> granted)
    {
        static YNode? TemplateOf(Step s) => s.Descriptor?.Handling == ActionHandling.ChildRun ? s.With?["template"] : null;
        foreach (var step in next.AllSteps)
        {
            if (TemplateOf(step) is not { } node)
                continue;
            var text = YamlWriter.Write(node);
            if (run.StepById(step.Id) is { } before && TemplateOf(before) is { } was && YamlWriter.Write(was) == text)
                continue;
            var reference = node.ScalarText() is { } scalar ? LibraryReference.TryParse(scalar) : null;
            if (reference is null || !granted.Any(g => g.Reference == reference))
                yield return $"{step.Id} starts template {node.ScalarText() ?? text.Trim()}, which is not in planning.templates";
        }
    }

    /// <summary>
    /// How a patch touches protected content (F3; docs/03 section 10.3): it removes or changes a protected step or a route out
    /// of it, or it leaves a protected step unrun that the run would otherwise run (LOG 210): one the run is at, or one on
    /// every path from where the run is to <c>end: completed</c>, every guarded route counted as possible. After the patch the
    /// run continues from where it is, from <c>resume_at</c>, and from the proposer's own routes.
    /// </summary>
    IEnumerable<string> ProtectedReasons(PatchDocument patch, Plan next, string? proposerId)
    {
        foreach (var op in patch.Changes)
            if (run.StepById(op.Target) is { Protected: true } target && (op.Op != "insert" || op.Position == "after"))
                yield return TouchesProtected(op.Op, target);
        // A step added inside protected content (a protected fragment, parallel or chain) changes it, whatever the operation.
        foreach (var added in next.AllSteps.Where(s => run.StepById(s.Id) is null && ProtectedSteps.InsideProtected(next, s)))
            yield return $"adds {added.Id} inside protected content (F3)";

        var before = position.Positions().Concat(proposerId is null ? [] : [proposerId]).ToList();
        // The proposer stays a way on: its routes are how the run leaves it whenever it runs again.
        var after = position.Positions().Where(id => id != proposerId).Concat(proposerId is null ? [] : [proposerId]).ToList();
        if (patch.ResumeAt is { } at && RunData.FindIn(next, next.AllSteps.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First()), at) is { } resume)
            after.Add(resume);
        foreach (var left in protectedSteps.StillToRun(run.Plan, before).Except(protectedSteps.StillToRun(next, after)))
            yield return $"leaves protected step {left} unrun (F3)";
    }

    public static string TouchesProtected(string op, Step target) => $"{op} touches protected step {target.Id} (F3)";

    public static string NeedsAmendProtected(string reason) => $"{reason}: a person's patch to protected content needs {Model.Overrides.AmendProtected}";

    public static PatchDocument? ReadPatch(string text, out DiagnosticBag d)
    {
        d = new DiagnosticBag();
        var node = YamlText.Parse(text, "patch", d);
        var patch = node is null || d.HasErrors ? null : PatchReader.Read(node, d);
        return d.HasErrors ? null : patch;
    }

    /// <summary>Who proposes a patch a step reports: an agent step is an agent, an action the engine, a decision a person.</summary>
    public static string ProposerOf(Step step) => step.Form switch
    {
        StepForm.Agent => "agent",
        StepForm.Decision => "human",
        _ => "engine",
    };

    /// <summary>Why a step may not propose to its parent's plan, as <see cref="Completed"/> refuses it, or null.</summary>
    public string? ParentRefusal(Step step) =>
        step.Agent?.Planning?.Targets.Contains("parent") != true ? $"{step.Id}: the step has no planning authority over its parent's plan (planning.targets)"
        : run.Info.ParentId is null ? $"{step.Id}: this run has no parent to send a patch to"
        : null;
}

/// <summary>
/// <c>plan.expand</c> as a deterministic patch (docs/04 section 6.2): each item of a list becomes a step,
/// added as a branch of the target <c>parallel</c> or chained after the target. No agent is involved, so the
/// same list always gives the same patch.
/// </summary>
public static class PlanExpansion
{
    public const int MaxItems = 500;

    /// <summary>
    /// Builds the patch for a <c>plan.expand</c> step from its list's items, against the core's current revision, with the
    /// <paramref name="inputs"/> check 31 passed at step start (<see cref="RunCore.StepSpec"/>), so what was checked is what is
    /// used (LOG 488). <c>step</c> is taken as written, since its expressions and <c>$.</c> paths belong to the steps it makes.
    /// </summary>
    public static (PatchDocument? Patch, string? Error) Build(RunCore core, string stepId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyList<YNode> items)
    {
        if (core.StepById(stepId) is not { Descriptor.Handling: ActionHandling.Expand, With: { } with } step)
            return (null, $"{stepId} is not a plan.expand step with inputs");
        if (items.Count > MaxItems)
            return (null, $"the list has {items.Count} items; plan.expand takes at most {MaxItems}");

        var shape = inputs.GetValueOrDefault("shape") as string ?? "parallel";
        var targetText = inputs.GetValueOrDefault("target") as string;
        var stepTemplate = with["step"] as YMap;
        if (targetText is null || stepTemplate is null)
            return (null, $"{stepId}: plan.expand needs target and step");
        if (core.Plan.FindStep(targetText, step.Scope) is not { } target)
            return (null, $"{stepId}: target '{targetText}' is not a step");
        var onOther = inputs.GetValueOrDefault("on_other") as string;
        if (shape == "chain" && onOther is null)
            return (null, $"{stepId}: a chain needs on_other");

        var mapped = new List<YMap>();
        for (var i = 0; i < items.Count; i++)
        {
            var (map, error) = Substitute(stepTemplate, items[i]);
            if (error is not null)
                return (null, $"{stepId}: item {i}: {error}");
            mapped.Add(new YMap(((YMap)map!).Entries.Where(e => e.Key.Text != "id").ToList(), map.Location));
        }

        // A parallel that earlier expansions filled is expanded again (docs/03 section 10.4): an item already expanded is kept,
        // a new or changed one added at the next free index, and a branch no item matches removed.
        var expandedBefore = shape == "parallel" ? Expanded(core, target) : [];
        var kept = new List<string>();
        var removed = new List<string>();
        var adding = mapped;
        if (expandedBefore.Count > 0)
        {
            var unmatched = new List<YMap>();
            var open = expandedBefore.ToList();
            foreach (var map in mapped)
            {
                var text = YamlWriter.Write(map);
                var at = open.FindIndex(b => b.Text == text);
                if (at < 0)
                {
                    unmatched.Add(map);
                    continue;
                }

                kept.Add(open[at].StepId);
                open.RemoveAt(at);
            }

            adding = unmatched;
            // A branch that is running or waiting is left for a person (docs/03 section 10.4).
            removed.AddRange(open.Select(b => b.StepId).Where(id => !core.IsBusy(id)));
        }

        var changes = new List<PatchOp>();
        var previous = target.Id;
        string? first = null;
        var next = shape == "parallel" ? NextFreeIndex(core, target) : 0;
        foreach (var map in adding)
        {
            var localId = $"{target.LocalId}_{next++}";
            var entries = new List<KeyValuePair<YScalar, YNode>> { new(new YScalar("id", true, map.Location), new YScalar(localId, true, map.Location)) };
            entries.AddRange(map.Entries);
            var stepMap = new YMap(entries, map.Location);
            var fullId = target.Scope.Prefix + localId;
            first ??= fullId;
            changes.Add(shape == "chain"
                ? new PatchOp("chain", previous, step.Location, Step: stepMap, OnOther: onOther)
                : new PatchOp("add_branch", target.Id, step.Location, Step: stepMap));
            previous = fullId;
        }

        // Added before removed, so a new branch never takes the place of one removed (Branch.Index).
        changes.AddRange(removed.Select(id => new PatchOp("remove_branch", target.Id, step.Location, Branch: id)));

        var expanded = step.ResolvedRoutes.FirstOrDefault(r => r.Outcome == "expanded")?.Target as ResolvedStep;
        var resumeAt = shape == "chain" && target.Id == step.Id
            ? first ?? expanded?.StepId
            : shape == "parallel" ? target.Id : expanded?.StepId ?? target.Id;
        var reason = $"plan.expand of {items.Count} item(s)";
        if (expandedBefore.Count > 0)
            reason += $": kept {Names(kept)}; added {Names(changes.Where(c => c.Op == "add_branch").Select(c => target.Scope.Prefix + c.Step!["id"].ScalarText()))}; removed {Names(removed)}";
        var patch = new PatchDocument(core.Run.Id, new Proposer("engine", step.Id), reason, core.State.Revision, resumeAt, changes, step.Location);
        return (patch, null);
    }

    static string Names(IEnumerable<string> ids) => ids.ToList() is { Count: > 0 } list ? string.Join(", ", list) : "none";

    /// <summary>
    /// The branches of a parallel that an engine's <c>add_branch</c> made (an earlier <c>plan.expand</c>), each with its step as
    /// the expansion wrote it, less its id: what an item now must equal to be the same item. Branches written in the template
    /// are not an expansion's.
    /// </summary>
    static List<(string StepId, string Text)> Expanded(RunCore core, Step target)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var op in core.State.Patches.Where(p => p.ProposedBy.Type == "engine").SelectMany(p => p.Changes))
            if (op is { Op: "add_branch", Step: { } map } && op.Target == target.Id && map["id"].ScalarText() is { } id)
                written[target.Scope.Prefix + id] = YamlWriter.Write(new YMap(map.Entries.Where(e => e.Key.Text != "id").ToList(), map.Location));
        return target.Container!.Branches.Where(b => b.Steps.Count > 0 && written.ContainsKey(b.Steps[0].Id))
            .Select(b => (b.Steps[0].Id, written[b.Steps[0].Id])).ToList();
    }

    /// <summary>
    /// The first index whose step id <c>&lt;target&gt;_&lt;index&gt;</c> this run has never used: one more than the highest so far,
    /// so a removed branch's id is not used again for another step (check 3). 0 on a first expansion.
    /// </summary>
    static int NextFreeIndex(RunCore core, Step target)
    {
        var prefix = $"{target.Scope.Prefix}{target.LocalId}_";
        var used = core.State.IdHistory.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
            .Select(id => int.TryParse(id[prefix.Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1)
            .DefaultIfEmpty(-1).Max();
        return used + 1;
    }

    /// <summary>
    /// Replaces each string <c>$.field</c> or <c>$.a.b</c> in the step with the item's value at that path. A path ending in
    /// <c>?</c> is optional: a map entry whose optional path the item lacks is left out (LOG 185).
    /// </summary>
    static (YNode? Node, string? Error) Substitute(YNode node, YNode item)
    {
        switch (node)
        {
            case YScalar s when !s.IsNull && s.Text.StartsWith("$.", StringComparison.Ordinal):
                YNode? value = item;
                foreach (var part in s.Text[2..].TrimEnd('?').Split('.'))
                    value = (value as YMap)?[part];
                return value is null ? (null, $"the item has no field {s.Text}") : (value, null);
            case YMap m:
                var entries = new List<KeyValuePair<YScalar, YNode>>();
                foreach (var (key, value2) in m.Entries)
                {
                    if (value2 is YScalar { IsNull: false } optional && optional.Text.StartsWith("$.", StringComparison.Ordinal) && optional.Text.EndsWith('?')
                        && Substitute(optional, item).Error is not null)
                        continue;
                    var (v, e) = Substitute(value2, item);
                    if (e is not null)
                        return (null, e);
                    entries.Add(new(key, v!));
                }

                return (new YMap(entries, m.Location), null);
            case YSeq q:
                var items = new List<YNode>();
                foreach (var x in q.Items)
                {
                    var (v, e) = Substitute(x, item);
                    if (e is not null)
                        return (null, e);
                    items.Add(v!);
                }

                return (new YSeq(items, q.Location), null);
            default:
                return (node, null);
        }
    }
}
