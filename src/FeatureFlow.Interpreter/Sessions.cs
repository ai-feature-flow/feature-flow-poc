using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>What a session opens with (<see cref="RunCore.SessionFacts"/>).</summary>
public sealed record SessionFacts(
    string Repository,
    string Folder,
    IReadOnlyList<SessionDocumentFile> Files,
    string Prompt,
    IReadOnlyDictionary<string, string> Context,
    IReadOnlyList<string> ChecksFrom,
    string SubmitOutcome,
    string? AbandonOutcome);

/// <summary>
/// What a session's import reads (<see cref="RunCore.SessionImport"/>): the action that imports and the outcome it reports, the
/// session's workspace and files, and the step's execution.
/// </summary>
public sealed record SessionImport(string ImportAction, string Outcome, string Repository, string Folder, IReadOnlyList<SessionDocumentFile> Files, int Execution);

/// <summary>
/// Interactive sessions on a decision step's gate (docs/04 section 4.4): the shell opens the session and says so
/// (<see cref="GateSessionOpened"/>); answers to that gate then follow the session's rules (<see cref="Answers.Route"/>).
/// </summary>
internal sealed class Sessions(RunData run, ArtifactLookup lookup, StepSpecs specs)
{
    /// <summary>
    /// A value a decision's <c>session</c> names (docs/03 section 2.3: its repository or folder), each <c>{ expr: }</c>
    /// evaluated now at the step. Throws <see cref="EvaluationException"/> when it cannot be evaluated.
    /// </summary>
    object? ResolveSessionValue(string stepId, YNode node, string where)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        return specs.Resolve(node, step, where, run.ReadFindings);
    }

    /// <summary>
    /// The decision step whose open gate <paramref name="waitId"/> has a session, or null. Only these are sessions: a gate whose
    /// plan declares <c>session</c> but that opened none is answered as any gate is.
    /// </summary>
    public Step? SessionStep(string waitId) =>
        run.State.Waits.FirstOrDefault(w => w.Id == waitId && w is { Kind: WaitKind.Gate, Session: true }) is { } wait
        && run.StepById(wait.StepId) is { Decision.Session: not null } step
            ? step
            : null;

    /// <summary>A session's repository (its own, else the run's first) and folder, evaluated now. Throws <see cref="EvaluationException"/>.</summary>
    public (string Repository, string Folder) SessionWorkspace(string stepId)
    {
        var step = run.StepById(stepId) ?? throw new EvaluationException($"{stepId} is not a step of plan revision {run.State.Revision}");
        var spec = step.Decision?.Session ?? throw new EvaluationException($"{stepId} declares no session");
        var repository = (spec.Repository is { } r ? ResolveSessionValue(stepId, r, "decision.session.repository") as string : null)
                         ?? run.Info.Repositories.FirstOrDefault()
                         ?? throw new EvaluationException($"{stepId}: the session names no repository and the run has none");
        var folder = spec.Folder is { } f ? ResolveSessionValue(stepId, f, "decision.session.folder") as string ?? "" : "";
        return (repository, folder);
    }

    /// <summary>
    /// What a session opens with (docs/04 section 4.4): its workspace, its files, each seeded from the artifact of its name the
    /// decision consumes, else the last submission (a re-entry); the rendered prompt; what the decision consumes, by key; the
    /// steps its checks stand for; and the outcomes a submission and an abandonment take. Throws <see cref="EvaluationException"/>.
    /// </summary>
    public SessionFacts SessionFacts(string stepId)
    {
        var (repository, folder) = SessionWorkspace(stepId);
        var step = run.StepById(stepId)!;
        var previous = run.State.Steps.GetValueOrDefault(stepId)?.Previous;
        var consumed = lookup.Consumed(stepId).Where(c => !c.LedgerView).ToList();
        string? Seed(string name) => consumed.FirstOrDefault(c => c.Name == name) is { Reference: { } reference } ? reference : previous?.Artifacts.GetValueOrDefault(name);
        var context = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in consumed.Where(c => c.Reference is not null))
            context[c.Key] = c.Reference!;
        var spec = step.Decision!.Session!;
        var prompt = step.Decision.Prompt is { Unbound: false } p ? specs.RenderPrompt(stepId, p.Text) ?? "" : "";
        return new SessionFacts(repository, folder, spec.Files.Select(f => new SessionDocumentFile(f.Path, f.Name, f.Type?.Text, Seed(f.Name))).ToList(),
            prompt, context, spec.ChecksFrom, StepContracts.SubmitOutcome(step), StepContracts.AbandonOutcome(step));
    }

    /// <summary>
    /// The files a session's import reads (<c>artifact.import</c>): by path, the artifact name each becomes and its type, with the
    /// session step's execution. Throws <see cref="EvaluationException"/> when its workspace cannot be evaluated.
    /// </summary>
    public SessionImport SessionImport(string stepId)
    {
        var (repository, folder) = SessionWorkspace(stepId);
        var files = run.StepById(stepId)!.Decision!.Session!.Files;
        return new SessionImport("artifact.import", "imported", repository, folder,
            files.Select(f => new SessionDocumentFile(f.Path, f.Name, f.Type?.Text, null)).ToList(), run.State.Steps.GetValueOrDefault(stepId)?.Executions ?? 0);
    }

    /// <summary>
    /// The later step a pre-submit check stands for and the session's decision step, or why the check is refused: the run has
    /// ended or is handing over, the session is not open or is being submitted, the revision is not a commit, or the step is not
    /// one of the session's <c>checks_from</c> or not an <see cref="SessionNames.CheckAction"/> step (LOG 238).
    /// </summary>
    public (string? Target, string? Session, string? Error) CheckTarget(SessionCheckArgs check, bool draining, Func<string, bool> submitting)
    {
        if (run.State.Status != RunStatus.Running)
            return (null, null, $"the run has ended ({run.State.Status.Name()})");
        if (draining)
            return (null, null, SessionNames.HandingOver);
        if (SessionNames.WaitOf(check.SessionId, run.Info.Id) is not { } waitId || SessionStep(waitId) is not { } session)
            return (null, null, $"session {check.SessionId} is not open in run {run.Info.Id}");
        if (submitting(waitId))
            return (null, null, $"session {check.SessionId} is being submitted");
        if (!SessionNames.IsCommit(check.Revision))
            return (null, null, $"check a full commit id, not '{check.Revision}': a branch can move");
        var checksFrom = session.Decision!.Session!.ChecksFrom;
        if (!checksFrom.Contains(check.StepId))
            return (null, null, $"{check.StepId} is not a check of session {check.SessionId} (checks_from: {string.Join(", ", checksFrom)})");
        if (run.Plan.FindStep(check.StepId, session.Scope) is not { } target)
            return (null, null, $"{check.StepId} names no step of the plan");
        if (target.Action != SessionNames.CheckAction)
            return (null, null, $"{check.StepId} is {(target.Form == StepForm.Action ? target.Action : $"a{(target.Form == StepForm.Agent ? "n agent" : " decision")} step")}: " +
                                $"only an {SessionNames.CheckAction} step can be run as a pre-submit check (LOG 238)");
        return (target.Id, session.Id, null);
    }

    /// <summary>
    /// A step that a session's <c>checks_from</c> names records the digest of what its activity received, as its checks recorded
    /// theirs, so the two can be compared (docs/09 section 4.2).
    /// </summary>
    public void NoteCheckInputs(string stepId, string? digest)
    {
        if (digest is not null && run.Plan.AllSteps.Any(s => s.Decision?.Session is { } spec && spec.ChecksFrom.Any(c => run.Plan.FindStep(c, s.Scope)?.Id == stepId)))
            run.Trace("check_inputs", stepId, digest);
    }
}
