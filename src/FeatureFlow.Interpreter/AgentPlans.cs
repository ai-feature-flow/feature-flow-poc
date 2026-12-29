using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Validation;

namespace FeatureFlow.Interpreter;

/// <summary>
/// The plan as an agent with planning authority sees it, and what the core would do with its patch now (design note s1, s3):
/// the answers to the workflow's <c>agent_plan</c>, <c>patch_preview</c> and <c>child_patch_preview</c> queries. Each is pure: a
/// preview runs the patch path's checks (<see cref="CheckPatch"/>) and none of its effects, so nothing enters the run's history.
/// </summary>
internal sealed class AgentPlans(RunData run, RunPosition position, PlanPatches patches)
{
    /// <summary>
    /// The plan as the agent step <see cref="AgentPlanQuery.StepKey"/> may see it. <c>self</c>: this run's plan, to a running agent
    /// step with <c>planning</c>. <c>parent</c>: <c>forward</c> to the parent's workflow when the step's <c>targets</c> has
    /// <c>parent</c>. <c>child</c> (asked of a parent, the key a running child's workflow id): this run's plan, without a step of
    /// its own and with only the organisation's part of the authority, which the asking child completes.
    /// </summary>
    public AgentPlanView AgentPlan(AgentPlanQuery query)
    {
        if (run.State.Status != RunStatus.Running)
            return PlanUnavailable(run.Info.Id, $"the run has ended ({run.State.Status.Name()})");
        var allowed = run.Options.AllowedRoles?.Order(StringComparer.Ordinal).ToList();
        if (query.Target == "child")
            return run.ChildStep(query.StepKey) is null
                ? PlanUnavailable(run.Info.Id, $"{query.StepKey} is not a running child of this run")
                : View(null, new AgentPlanAuthority([], patches.WhyApprove(), allowed));
        if (AgentStepOf(query.StepKey) is not ({ } step, var execution))
            return PlanUnavailable(run.Info.Id, $"{query.StepKey} is not a running agent step of this run");
        if (step.Agent?.Planning is not { } planning)
            return PlanUnavailable(run.Info.Id, $"{step.Id} has no planning authority (docs/04 section 6.1)");
        return query.Target switch
        {
            "self" when !planning.Targets.Contains("self") => PlanUnavailable(run.Info.Id, PlanPatches.NoSelfAuthority(step.Id)),
            "self" => View(new AgentPlanSelf(step.Id, execution), new AgentPlanAuthority(planning.Targets, patches.WhyApprove(), allowed)),
            "parent" when patches.ParentRefusal(step) is { } refusal => PlanUnavailable(run.Info.Id, refusal),
            "parent" => PlanForward(run.Info.Id, run.Info.ParentId!),
            _ => PlanUnavailable(run.Info.Id, $"target must be self or parent, not '{query.Target}'"),
        };
    }

    public static AgentPlanView PlanForward(string runId, string parentWorkflowId) =>
        new(AgentPlanView.Forward, null, parentWorkflowId, runId, "", 0, null, null, "", [], []);

    /// <summary>
    /// What the core would do now with an agent step's patch (YAML), as <see cref="Completed"/> would when the step reports it.
    /// To the parent, only the authority is checked here and the answer is <c>forward</c>: the parent's core decides.
    /// </summary>
    public PatchPreview PreviewPatch(PatchPreviewQuery query)
    {
        if (run.State.Status != RunStatus.Running)
            return PreviewUnavailable(run.State.Revision, $"the run has ended ({run.State.Status.Name()})");
        if (AgentStepOf(query.StepKey) is not ({ } step, _))
            return PreviewUnavailable(run.State.Revision, $"{query.StepKey} is not a running agent step of this run");
        if (query.ToParent)
            return patches.ParentRefusal(step) is { } refusal
                ? new PatchPreview(PatchPreview.Refused, [], [refusal], run.State.Revision, null)
                : new PatchPreview(PatchPreview.Forward, [], [], run.State.Revision, run.Info.ParentId);
        if (PlanPatches.ReadPatch(query.Patch, out var unread) is not { } patch)
            return new PatchPreview(PatchPreview.Refused, [], Errors(unread), run.State.Revision, null);
        var (d, _, pending) = patches.CheckPatch(patch with { ProposedBy = new Proposer(PlanPatches.ProposerOf(step), step.Id) }, step);
        return Preview(d, pending);
    }

    /// <summary>What this run's core would do now with a patch from a running child's agent step, as <see cref="ProposeFromChild"/> would.</summary>
    public PatchPreview PreviewChildPatch(ChildPatchPreviewQuery query)
    {
        if (run.State.Status != RunStatus.Running)
            return PreviewUnavailable(run.State.Revision, $"the run has ended ({run.State.Status.Name()})");
        if (run.ChildStep(query.ChildWorkflowId) is not { } childStep || run.StepById(childStep) is not { Descriptor.Handling: ActionHandling.ChildRun })
            return PreviewUnavailable(run.State.Revision, $"{query.ChildWorkflowId} is not a running child of this run");
        if (PlanPatches.ReadPatch(query.Patch, out var unread) is not { } patch)
            return new PatchPreview(PatchPreview.Refused, [], Errors(unread), run.State.Revision, null);
        var (d, _, pending) = patches.CheckPatch(patch with { ProposedBy = new Proposer("agent", query.ProposerStepId) }, null, fromChild: true);
        return Preview(d, pending);
    }

    public static AgentPlanView PlanUnavailable(string runId, string? message) =>
        new(AgentPlanView.Unavailable, message, null, runId, "", 0, null, null, "", [], []);

    public static PatchPreview PreviewUnavailable(int revision, string message) =>
        new(PatchPreview.Unavailable, [], [message], revision, null);

    PatchPreview Preview(DiagnosticBag d, IReadOnlyList<string> pending) =>
        d.HasErrors
            ? new PatchPreview(PatchPreview.Refused, [], Errors(d), run.State.Revision, null)
            : new PatchPreview(pending.Count > 0 ? PatchPreview.NeedsApproval : PatchPreview.Applies, pending, [], run.State.Revision, null);

    /// <summary>The running agent step whose current execution has the key <c>&lt;run&gt;/&lt;step&gt;/&lt;execution&gt;</c>, or null.</summary>
    (Step Step, int Execution)? AgentStepOf(string stepKey)
    {
        foreach (var id in run.State.InFlight)
            if (run.StepById(id) is { Form: StepForm.Agent } step && run.StepKey(id, run.Executions(id)) == stepKey)
                return (step, run.Executions(id));
        return null;
    }

    static IReadOnlyList<string> Errors(DiagnosticBag d) => d.Where(x => x.Blocks).Select(x => $"patch check {x.Check}: {x.Message}").ToList();

    AgentPlanView View(AgentPlanSelf? self, AgentPlanAuthority authority)
    {
        var statuses = StepStatuses();
        var steps = run.Plan.AllSteps.Select(s => new AgentPlanStep(s.Id, s.Scope.ContainerId, ReadableForm.Form(s), ReadableForm.RoleOrAction(s),
            s.Outcomes().Select(o => new AgentPlanOutcome(o.Name, o.Class.Name(),
                s.ResolvedRoutes.FirstOrDefault(r => r.Outcome == o.Name) is { } route ? ReadableForm.Show(route.Target) : null)).ToList(),
            s.Protected, statuses.GetValueOrDefault(s.Id) ?? "pending", s.Source is { } written ? YamlBlocks.BlockYaml(written) : null)).ToList();
        return new AgentPlanView(AgentPlanView.Ok, null, null, run.Info.Id, run.Plan.Document.Level ?? "run", run.State.Revision, self, authority,
            ReadableForm.Render(run.Plan, statuses), position.Positions(), steps);
    }

    /// <summary>
    /// Each step's status as the API's plan view names it (<c>running</c>, <c>done(&lt;outcome&gt;)</c>, <c>waiting(&lt;kind&gt;)</c>),
    /// from the core's state; a step not yet run has none. A wait shows only its kind.
    /// </summary>
    Dictionary<string, string> StepStatuses()
    {
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, record) in run.State.Steps)
            if (record.Current?.Outcome is { } outcome)
                statuses[id] = $"done({outcome})";
        foreach (var id in run.State.InFlight)
            statuses[id] = "running";
        foreach (var wait in run.State.Waits.Where(w => w.StepId.Length > 0))
            statuses[wait.StepId] = $"waiting({wait.Kind.Name()})";
        return statuses;
    }
}
