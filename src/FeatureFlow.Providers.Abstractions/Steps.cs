using FeatureFlow.Model.Plans;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>An outcome a step may report, with its class: <c>success</c>, <c>failure</c>, <c>blocked</c> or <c>~</c>.</summary>
public sealed record OutcomeSpec(string Name, string Class);

/// <summary>An artifact a step promises: for one outcome, or for every success outcome when <see cref="Outcome"/> is null.</summary>
public sealed record ArtifactSpec(string? Outcome, string Name)
{
    /// <summary>Its declared artifact type, a library reference (<c>std:artifact_types/requirements</c>), when the step names one.</summary>
    public string? Type { get; init; }
}

/// <summary>
/// What a step must report (docs/03 section 7, docs/04 section 3.3): its outcomes, the outputs it publishes with
/// their types, and the artifacts it promises. <see cref="ZeroOutputs"/> holds every published output at its
/// type's zero value, as JSON text, for providers that report no values of their own.
/// </summary>
public sealed record StepContract(
    IReadOnlyList<OutcomeSpec> Outcomes,
    IReadOnlyDictionary<string, string> OutputTypes,
    IReadOnlyList<ArtifactSpec> Artifacts,
    IReadOnlyDictionary<string, string> ZeroOutputs)
{
    /// <summary>The outputs the step itself reports, as against those the engine publishes for it (docs/04 section 3.6).</summary>
    public IReadOnlyList<string> Reported { get; init; } = [];

    public string? FirstSuccess => Outcomes.FirstOrDefault(o => o.Class == "success")?.Name;

    /// <summary>The artifacts promised for an outcome.</summary>
    public IEnumerable<string> ArtifactsFor(string outcome) =>
        Artifacts.Where(a => a.Outcome == outcome || (a.Outcome is null && Outcomes.Any(o => o.Name == outcome && o.Class == "success")))
            .Select(a => a.Name).Distinct();
}

/// <summary>What one step reported. Output values are JSON text; artifacts are references into the artifact store.</summary>
public sealed record StepReport(
    string Outcome,
    IReadOnlyDictionary<string, string> Outputs,
    IReadOnlyDictionary<string, string> Artifacts,
    string? Summary = null,
    string? Patch = null,
    bool PatchToParent = false)
{
    /// <summary>
    /// A library override an agent with planning authority proposes (docs/05 section 6): <c>item</c>, a library reference,
    /// and <c>with</c>, the new content. It never applies at once; it becomes a patch approval for a person (M7).
    /// </summary>
    public IReadOnlyDictionary<string, string>? LibraryOverride { get; init; }
}

/// <summary>Who the step is: enough for a provider to find its work and for a fake to find its script.</summary>
public sealed record StepIdentity(string RunId, string Template, string StepId, int Execution, string IdempotencyKey)
{
    /// <summary>
    /// The run whose id names the work that outlives a run, its pull requests and its agents' kept commits: the first of a line
    /// of restarted runs. Null for a run that restarts none (<see cref="RunId"/>).
    /// </summary>
    public string? WorkRunId { get; init; }
}

/// <summary>
/// An agent step's settings, as the workflow resolved them from the plan (docs/04 section 3): the role's write
/// access and tool classes, the rendered task, the limits, the run's branches, and the artifacts it consumes.
/// <see cref="Runtime"/> and <see cref="Model"/> follow its role through the run's <c>role_mapping</c>, fixed at its start
/// (LOG 267); null for the installation's default runtime and that runtime's own model. <see cref="RunContext"/> is what the
/// run has learned that the agent should read before its task (docs/04 section 3.5), rendered by the core; <see cref="Causes"/>
/// is why this execution runs again, addressed to the step whatever its context (LOG 513).
/// </summary>
public sealed record AgentStepSpec(
    string WriteAccess,
    IReadOnlyList<string> Tools,
    string? TaskText,
    string? TaskLibrary,
    IReadOnlyList<string> Skills,
    int CorrectionTurns,
    int QuestionsMax,
    TimeSpan QuestionsTimeout,
    bool Push,
    string OnUncommitted,
    string Level,
    IReadOnlyDictionary<string, string> Branches,
    IReadOnlyDictionary<string, string> ParentBranches,
    IReadOnlyDictionary<string, string> Consumed,
    string WorkflowId,
    string LockRef,
    string? TrackerIssue = null,
    string? Runtime = null,
    string? Model = null,
    string? RunContext = null,
    string? Causes = null,
    PlanningGrant? Planning = null);

/// <summary>One step for an activity to carry out. <see cref="Agent"/> is set for an agent step from M4.</summary>
public sealed record StepCall(StepIdentity Step, string Form, string What, IReadOnlyDictionary<string, string> Inputs, StepContract Contract, bool DryRun,
    TimeSpan? Timeout, AgentStepSpec? Agent = null);

/// <summary>How a step's activity ended: with a report, a work failure, or unable to answer (docs/04 section 1).</summary>
public sealed record StepOutcome(string Kind, StepReport? Report, string? Reason, IReadOnlyList<string>? Events = null)
{
    public const string Reported = "reported";
    public const string WorkFailed = "work_failed";
    public const string CannotAnswer = "cannot_answer";

    /// <summary>
    /// An engine action needs a person's decision before it acts (<c>&lt;level&gt;.merge_action</c>, docs/04
    /// section 4.5): the run opens it and starts the same execution again, which goes on watching. <see cref="Reason"/> is
    /// what the person decides.
    /// </summary>
    public const string Decide = "decide";

    /// <summary>The choices of the decision to open (<see cref="Decide"/>) where they are not the usual approve and reject; null otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Choices { get; init; }

    /// <summary>
    /// The <c>findings</c> namespace as a findings action left the ledger (docs/03 section 5.3), which the workflow gives the
    /// core before the step's outcome, so its routes read the new counts. Null for every other step.
    /// </summary>
    public IReadOnlyDictionary<string, long>? Findings { get; init; }

    /// <summary>The ledger version <see cref="Findings"/> was read at: the core keeps the newest (review F3).</summary>
    public long FindingsVersion { get; init; }

    /// <summary>
    /// The digest of the call and scope the engine-action activity received (pre-submit parity, docs/09 section 4.2), so a
    /// session's check and the later step are compared on what they were actually given. Null from other activities.
    /// </summary>
    public string? Inputs { get; init; }
}

/// <summary>The engine's endpoints as the agent in a sandbox reaches them, with the step's token (docs/02 section 4.2).</summary>
public sealed record EngineEndpoints(IReadOnlyList<string> AgentUrls, string ModelBaseUrl, string StepToken)
{
    /// <summary>
    /// The prefix a runtime may put before the step's token on a model request, for a CLI that accepts only a GitHub token
    /// (Copilot CLI, LOG 496); the model route drops one.
    /// </summary>
    public const string GitHubTokenPrefix = "ghs_";
}

/// <summary>Where an agent works in its sandbox: the checkout, its output folder, the inputs manifest and its home (DR17, DR19).</summary>
public sealed record AgentPaths(string Checkout, string Output, string InputsManifest, string Home, string Client)
{
    /// <summary>The layout every sandbox uses: the checkout, the output folder, staged inputs, the runtime's home and the sandbox client.</summary>
    public static readonly AgentPaths Default = new("/ff/work", "/ff/out", "/ff/inputs/manifest.json", "/ff/home", "/ff/bin/ff-sandbox");
}

/// <summary>
/// An agent step's task (docs/06 section 3.2): the role, the rendered task with the reporting preamble, the tool
/// classes, the engine's endpoints and the step's token, the paths in the sandbox, and the model. M3's scripted
/// runtime reads only the identity, role, inputs and contract.
/// </summary>
public sealed record AgentTask(StepIdentity Step, string Role, string? TaskText, IReadOnlyDictionary<string, string> Inputs, StepContract Contract)
{
    public IReadOnlyList<string> Tools { get; init; } = [];
    public string WriteAccess { get; init; } = "none";
    public EngineEndpoints? Engine { get; init; }
    public AgentPaths? Paths { get; init; }

    public bool Questions { get; init; }

    /// <summary>The model the step's role maps to (LOG 267); null for the runtime instance's own <c>model</c>.</summary>
    public string? Model { get; init; }

    /// <summary>Which session of the step this is: 1 for the first; each continuation (a correction turn, a resume) adds one.</summary>
    public int Session { get; init; } = 1;

    /// <summary>The step's planning authority, which offers it <c>inspect_plan</c> and <c>propose_patch</c>; null without <c>planning</c>.</summary>
    public PlanningGrant? Planning { get; init; }
}

/// <summary>
/// An agent step's limits: its timeout, correction turns, and the longest a question may wait, which the
/// runtime's tool timeout must exceed (DR16).
/// </summary>
public sealed record AgentLimits(TimeSpan? Timeout, int CorrectionTurns, TimeSpan? QuestionsTimeout = null)
{
    /// <summary><c>limits.timeout</c> when a step sets none (docs/04 section 3).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(4);

    /// <summary><c>questions.timeout</c> when a step sets none: long enough for a question left overnight (docs/04 section 3.4).</summary>
    public static readonly TimeSpan DefaultQuestionsTimeout = TimeSpan.FromHours(24);
}

public sealed record AgentSession(string Id, string Runtime);

/// <summary>
/// A session's progress: whether it has finished, how many messages the agent has sent, and the activity entries read
/// since the last call (none from a runtime that does not read its output as it runs).
/// </summary>
public sealed record AgentProgress(bool Finished, int Turns)
{
    public IReadOnlyList<ActivityEntry> Activity { get; init; } = [];
}

/// <summary>Why a session ended, as the runtime saw it.</summary>
public static class SessionEnd
{
    /// <summary>The runtime finished its turn normally.</summary>
    public const string Completed = "completed";

    /// <summary>The runtime could not reach its model: an infrastructure failure, resumable (SP5 N1).</summary>
    public const string ModelUnreachable = "model_unreachable";

    /// <summary>The sandbox client ended the session because the engine stayed unreachable (LOG 60).</summary>
    public const string EngineUnreachable = "engine_unreachable";

    /// <summary>The runtime exited with an error of its own.</summary>
    public const string Failed = "failed";

    /// <summary>The session's process was lost, as when its sandbox restarted: resumable.</summary>
    public const string Lost = "lost";

    /// <summary>The model refused the requests permanently (authentication, permission): a configuration fault, not resumable.</summary>
    public const string ModelRefused = "model_refused";
}

/// <summary>
/// What the runtime read when a session ended: how it ended, its usage, the files the agent opened where the
/// runtime streams its tool calls, and the transcript. <see cref="Report"/> is a fake runtime's own report; a real
/// agent reports through the engine's <c>report</c> tool, which the engine records (L5).
/// </summary>
public sealed record AgentResult(
    StepReport? Report,
    string End,
    string? Detail = null,
    long InputTokens = 0,
    long OutputTokens = 0,
    IReadOnlyList<string>? FilesOpened = null,
    string? Transcript = null)
{
    /// <summary>
    /// The shortest time the runtime's clients keep failing against the engine before they stop the session: a real
    /// "engine unreachable" stop follows at least this long with no call reaching the engine (LOG 98).
    /// </summary>
    public TimeSpan? QuietWindow { get; init; }
}

/// <summary>
/// The agent runtime (docs/06 section 3.2). From M4 it runs in a sandbox, with hooks and the engine MCP server
/// configured from the task. A report through the engine's <c>report</c> tool is recorded by the engine; the
/// result read here says how the session ended. <see cref="SandboxedAgentRuntime"/> holds the lifecycle of a runtime
/// whose CLI runs in a sandbox.
/// </summary>
public interface IAgentRuntimeProvider : IProvider
{
    Task<ProviderResult<AgentSession>> StartAsync(SandboxHandle sandbox, AgentTask task, AgentLimits limits, CancellationToken cancellationToken);

    /// <summary>Re-attaches to a session still running in the sandbox, by the step's key; <c>not_found</c> when none runs.</summary>
    Task<ProviderResult<AgentSession>> AttachAsync(SandboxHandle sandbox, AgentTask task, CancellationToken cancellationToken) =>
        Task.FromResult(ProviderResult<AgentSession>.Failure("not_found", "this runtime cannot re-attach"));

    /// <summary>
    /// Continues a session that ended, from its recorded reference, with a further message: the errors of a
    /// rejected report (a correction turn), or word that the previous attempt was interrupted.
    /// </summary>
    Task<ProviderResult<AgentSession>> ResumeAsync(SandboxHandle sandbox, string sessionRef, CancellationToken cancellationToken);

    Task<ProviderResult<AgentSession>> ContinueAsync(SandboxHandle sandbox, AgentTask task, AgentLimits limits, string message, CancellationToken cancellationToken) =>
        Task.FromResult(ProviderResult<AgentSession>.Failure("capability_missing", "this runtime cannot continue a session"));

    Task<ProviderResult<AgentProgress>> GetProgressAsync(AgentSession session, CancellationToken cancellationToken);

    Task<ProviderResult<AgentResult>> GetResultAsync(AgentSession session, CancellationToken cancellationToken);

    Task<ProviderResult<Unit>> StopAsync(AgentSession session, CancellationToken cancellationToken);
}
