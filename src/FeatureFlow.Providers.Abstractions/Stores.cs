using FeatureFlow.Model.Plans;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>A content-addressed artifact: <c>sha256:&lt;hex&gt;</c>.</summary>
public sealed record ArtifactRef(string Id);

public interface IArtifactStoreProvider : IProvider
{
    Task<ProviderResult<ArtifactRef>> PutAsync(Stream content, CancellationToken cancellationToken);

    Task<ProviderResult<Stream>> GetAsync(ArtifactRef reference, CancellationToken cancellationToken);
}

public interface ISecretsProvider : IProvider
{
    Task<ProviderResult<string>> ResolveAsync(string reference, CancellationToken cancellationToken);
}

// Records the record store holds. The API reads only these, never Temporal queries.

/// <summary>
/// A run: its status, template and parent. Written again whenever it changes; a write replaces a record no newer than
/// itself (by <see cref="UpdatedAt"/>), so a late write never undoes a newer one. <see cref="Level"/> is its plan's
/// level, <see cref="ParentStepId"/> the parent's step that started it, <see cref="TrackerIssue"/> the issue key it was
/// started for with the issue's title and link where read, and <see cref="StartedAt"/> when it first started; all null
/// on a run recorded before them. <see cref="RestartedFrom"/> is the ended run it restarts, else null.
/// </summary>
public sealed record RunRecord(
    string RunId,
    string? ParentRunId,
    string Template,
    string Status,
    string Requester,
    IReadOnlyList<string> Repositories,
    bool DryRun,
    DateTimeOffset UpdatedAt,
    string? Detail,
    string? Level = null,
    string? ParentStepId = null,
    string? TrackerIssue = null,
    string? TrackerTitle = null,
    string? TrackerUrl = null,
    DateTimeOffset? StartedAt = null,
    string? RestartedFrom = null);

/// <summary>
/// A durable wait for a person: a decision, an intervention or a patch approval, open or answered. A record with
/// <see cref="Open"/> false closes the wait and keeps the rest of what the opening record said. <see cref="Prompt"/> is
/// the text to show (a gate's rendered prompt, a question's text, else the engine's reason); "reason" means only a
/// person's. <see cref="Consumed"/> is what a gate's step consumed when it opened, by reference, so a person answers on
/// those exact revisions. <see cref="ReasonRequired"/> is the choices a person must give a reason for, those that route
/// the step as a failure or end the run; null on a wait recorded before it. <see cref="Cause"/> is why an intervention
/// stopped its step, and <see cref="Patch"/> the patch a patch approval waits on; null otherwise.
/// </summary>
public sealed record WaitRecord(
    string RunId,
    string WaitId,
    string Kind,
    string StepId,
    string DecisionType,
    string Prompt,
    IReadOnlyList<string> Choices,
    bool Open,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<ConsumedRef>? Consumed = null,
    IReadOnlyList<string>? ReasonRequired = null,
    WaitCause? Cause = null,
    WaitPatch? Patch = null);

/// <summary>
/// Why an intervention stopped a step: the step, the outcome it ended with, the core's reason, the step's own last summary,
/// its attempts used and allowed (null for a decision), and every time it was sent back, oldest first.
/// </summary>
public sealed record WaitCause(
    string StepId,
    string? Outcome,
    string Reason,
    string? Said,
    int? AttemptsUsed,
    long? AttemptsAllowed,
    IReadOnlyList<SentBack> SentBack);

/// <summary>A time a step was sent back: its execution, the step and outcome that sent it back where known, and the text.</summary>
public sealed record SentBack(int Execution, string? ByStep, string? Outcome, string Text);

/// <summary>
/// A plan patch a patch approval waits on: the proposer's type and step, its reason, why it needs approval, the step the
/// run resumes at, the plan revision it applies to, whether a child run proposed it, and the patch as
/// <c>PatchReader.Write</c> wrote it.
/// </summary>
public sealed record WaitPatch(
    string ProposerType,
    string? ProposerStepId,
    string? Reason,
    IReadOnlyList<string> NeedsApproval,
    string? ResumeAt,
    long BaseRevision,
    bool FromChild,
    string Document);

/// <summary>
/// A step's counters in a run, written when they change; the last write per run and step wins: how often it ran, its
/// attempts used, allowed (with grants; null for a decision) and granted.
/// </summary>
public sealed record StepStateRecord(
    string RunId,
    string StepId,
    int Executions,
    int AttemptsUsed,
    long? AttemptsAllowed,
    long AttemptsGranted,
    DateTimeOffset UpdatedAt);

/// <summary>
/// A pull request as a run's step last read it, written when it changed; the last write per run, repository and number
/// wins. <see cref="Files"/> and <see cref="Checks"/> are null where that read did not fetch them.
/// </summary>
public sealed record PullRequestRecord(
    string RunId,
    string Repository,
    int Number,
    string StepId,
    PullRequestState State,
    IReadOnlyList<PullRequestFile>? Files,
    CheckStatus? Checks,
    DateTimeOffset ReadAt);

/// <summary>
/// A registered repository: its name (<c>owner/name</c>), host, link and default branch, and who registered it and
/// when. The last write per name wins.
/// </summary>
public sealed record RepositoryRecord(string Name, string Host, string? Url, string? DefaultBranch, string RegisteredBy, DateTimeOffset At);

/// <summary>
/// An artifact a gate's step consumed: its key as staged (<c>name</c>, <c>parent/name</c>,
/// <c>child/&lt;step&gt;/name</c>), its name and reference.
/// </summary>
public sealed record ConsumedRef(string Key, string Name, string? Ref);

/// <summary>An open wait of a run still going, with its run: what <see cref="Queries.OpenWaits"/> returns.</summary>
public sealed record OpenWaitRecord(WaitRecord Wait, RunRecord Run);

/// <summary>
/// One entry of a run's timeline, numbered in the order the run recorded it. <see cref="Detail"/> is for people; code reads
/// the fields after it, each null where the kind has none and on an entry recorded before them: the execution a
/// <c>started</c> or <c>resumed</c> entry begins, the outcome of a <c>completed</c>, <c>skip_set</c> or <c>skipped</c> one, the
/// wait and person of a <c>question_answered</c> one, and the number of a <c>reminded</c> one.
/// </summary>
public sealed record TimelineRecord(
    string RunId,
    long Sequence,
    string Kind,
    string StepId,
    string? Detail,
    DateTimeOffset At,
    int? Execution = null,
    string? Outcome = null,
    string? WaitId = null,
    string? Actor = null,
    int? Reminder = null);

/// <summary>How far a person's answer or override got (<see cref="AnswerRecord.State"/>, <see cref="OverrideRecord.State"/>).</summary>
public static class DeliveryStates
{
    /// <summary>Recorded before it is delivered to the run.</summary>
    public const string Sent = "sent";

    /// <summary>An answer that waits for more people to give the same one (<c>min_count</c>); not delivered.</summary>
    public const string Pending = "pending";

    /// <summary>The run replied to it, or it needs no delivery (a grant of a role).</summary>
    public const string Delivered = "delivered";

    /// <summary>The run refused it, or could not be reached.</summary>
    public const string Refused = "refused";
}

/// <summary>
/// An answer or override from a person, recorded by the API with the authenticated actor before it is delivered.
/// <see cref="Reason"/> is the person's reason. <see cref="State"/> is how far it got (<see cref="DeliveryStates"/>;
/// null on a record written before it), and <see cref="Result"/> says so to people.
/// </summary>
public sealed record AnswerRecord(string RunId, string WaitId, string Actor, string Answer, string Result, DateTimeOffset At, string? Reason = null,
    string? State = null);

/// <summary>
/// A change the record store wrote, numbered in commit order by the store itself as it appends: a run's records changed
/// (<c>run_changed</c>), one of its waits opened or closed (<c>wait_opened</c>, <c>wait_closed</c>, with <see cref="WaitId"/>),
/// or a step's page changed: its live activity, a finding event it wrote or its agent's events (<c>step_changed</c>, with <see cref="StepId"/>).
/// </summary>
public sealed record ChangeRecord(long Sequence, string RunId, string Kind, string? WaitId, DateTimeOffset At, string? StepId = null);

/// <summary>
/// The kinds of <see cref="ChangeRecord"/>, and the changes a batch makes, which every record store writes in the same
/// transaction as the batch.
/// </summary>
public static class ChangeKinds
{
    public const string RunChanged = "run_changed";
    public const string WaitOpened = "wait_opened";
    public const string WaitClosed = "wait_closed";
    public const string StepChanged = "step_changed";

    /// <summary>
    /// From the kinds' declared effects (<see cref="RecordKinds"/>): one <c>run_changed</c> per distinct run whose
    /// <see cref="ChangeEffect.RunChanged"/> records the batch writes, in the order first written; then one
    /// <c>wait_opened</c> or <c>wait_closed</c> per wait record; then one <c>step_changed</c> per distinct run and step that its
    /// <see cref="ChangeEffect.StepChanged"/> records name (<see cref="RecordKind.StepOf"/>): activity, finding events and
    /// agent events by step key; activity and agent events change no run. Nothing for a batch of other records
    /// (repositories are no run's), nor for a record that names no step (an agent session's events).
    /// </summary>
    public static IReadOnlyList<(string RunId, string Kind, string? WaitId, string? StepId)> Of(RecordBatch batch)
    {
        IEnumerable<(RecordKind Kind, object Record)> Raising(ChangeEffect effect) =>
            RecordKinds.All.Where(k => k.Raises.HasFlag(effect)).SelectMany(k => (k.Of(batch) ?? []).Select(r => (k, r)));
        return
        [
            .. Raising(ChangeEffect.RunChanged).Select(x => x.Kind.RunId(x.Record)!).Distinct(StringComparer.Ordinal)
                .Select(r => (r, RunChanged, (string?)null, (string?)null)),
            .. Raising(ChangeEffect.WaitOpenedOrClosed).Select(x => (x.Kind.RunId(x.Record)!, x.Kind.Opens!(x.Record) ? WaitOpened : WaitClosed,
                (string?)x.Kind.Column("wait_id").Value(x.Record), (string?)null)),
            .. Raising(ChangeEffect.StepChanged).Select(x => (Run: x.Kind.RunId(x.Record), Step: x.Kind.StepOf!(x.Record)))
                .Where(s => s is { Run: not null, Step: { Length: > 0 } }).Distinct()
                .Select(s => (s.Run!, StepChanged, (string?)null, s.Step)),
        ];
    }
}

/// <summary>A run's library lock, by artifact reference.</summary>
public sealed record LockRecord(string RunId, string LockRef, DateTimeOffset At);

// Records of agent steps. The hook endpoint and engine MCP server keep nothing in a replica's memory: any replica
// serves any step from its token and these records.

/// <summary>
/// An agent step attempt, written by the agent step activity before the agent starts, keyed by the step's
/// idempotency key: its contract and limits, which the <c>report</c> and <c>ask_human</c> tools enforce.
/// <paramref name="Attempt"/> names the activity attempt that wrote it, the step's latest: an earlier one whose worker
/// still lives finds itself superseded.
/// </summary>
public sealed record AgentStepRecord(
    string StepKey,
    string RunId,
    string WorkflowId,
    string StepId,
    string Level,
    StepContract Contract,
    AgentStepLimits Limits,
    DateTimeOffset At,
    bool Revoked = false,
    string? Attempt = null);

/// <summary>A call of the <c>report</c> tool: accepted, or rejected with its errors. Appended, numbered per step.</summary>
public sealed record ReportRecord(string StepKey, int Sequence, bool Accepted, StepReport? Report, IReadOnlyList<string> Errors, DateTimeOffset At);

/// <summary>
/// A question an agent asked, by the id the sandbox client gave it, so a retried call finds the same question. Written
/// <c>open</c> by the endpoint and <c>answered</c> or <c>timed_out</c> by the run; the last write wins.
/// </summary>
public sealed record QuestionRecord(
    string StepKey,
    string RunId,
    string QuestionId,
    string Text,
    IReadOnlyList<string> Options,
    string Status,
    string? Answer,
    DateTimeOffset At)
{
    public const string Open = "open";
    public const string Answered = "answered";
    public const string TimedOut = "timed_out";
}

/// <summary>
/// Something that happened during a step: a hook call and its decision, a push, model usage. Appended. <see cref="Detail"/> is
/// for people; code reads <see cref="Data"/>, null where no code needs it and on an event recorded before it.
/// </summary>
public sealed record AgentEventRecord(string StepKey, string Kind, string Detail, DateTimeOffset At, AgentEventData? Data = null);

/// <summary>What code reads of an <see cref="AgentEventRecord"/>, each field null where the event's kind has none.</summary>
public sealed record AgentEventData
{
    public string? Repository { get; init; }

    /// <summary>A commit: where the step started, or what it asked about, waits on or made.</summary>
    public string? Revision { get; init; }

    /// <summary>What the event made, by reference: an artifact, or a provider's id of a CI run or a review.</summary>
    public string? Reference { get; init; }

    public string? Url { get; init; }

    /// <summary>The number of an agent session that started or, with <see cref="End"/>, ended.</summary>
    public int? Session { get; init; }

    /// <summary>How the session ended (<see cref="SessionEnd"/>); null while it runs.</summary>
    public string? End { get; init; }

    /// <summary>The HTTP status a model request was answered with.</summary>
    public int? Status { get; init; }

    /// <summary>Why a model request failed, for people; null for one that did not, and for one the proxy does not forward.</summary>
    public string? ModelError { get; init; }

    /// <summary>The file a tool call opened.</summary>
    public string? File { get; init; }

    public string? QuestionId { get; init; }

    public StagedPatch? Patch { get; init; }
}

/// <summary>
/// A plan patch an agent has staged: its target (<c>self</c> or <c>parent</c>), the patch document's text and the
/// revision it was checked against.
/// </summary>
public sealed record StagedPatch(string Target, string Patch, int Revision);

/// <summary>
/// One completed event of an agent session while it runs (live activity): a message, reasoning, a tool call starting or
/// finishing, a notice or error, or the <c>truncated</c> marker once the session's cap is reached. <see cref="Sequence"/> is
/// the event's place among the session's entries from the start of its output, so a re-read appends nothing: kept once per run, step, execution,
/// session and sequence. <see cref="Text"/> is a message, reasoning, notice or a tool call's summary; <see cref="Detail"/> a
/// tool call's arguments or the tail of its output.
/// </summary>
public sealed record ActivityRecord(
    string RunId,
    string StepId,
    int Execution,
    int Session,
    int Sequence,
    string Kind,
    string? CallId,
    string? Name,
    string? Text,
    string? Detail,
    bool Failed,
    DateTimeOffset At);

/// <summary>The kinds of <see cref="ActivityRecord"/>.</summary>
public static class ActivityKinds
{
    public const string Message = "message";
    public const string Reasoning = "reasoning";
    public const string ToolStarted = "tool_started";
    public const string ToolFinished = "tool_finished";
    public const string Notice = "notice";
    public const string Error = "error";

    /// <summary>The session's cap was reached: written once, at sequence <see cref="int.MaxValue"/>; nothing more is recorded.</summary>
    public const string Truncated = "truncated";
}

// The findings ledger: one FindingRecord per finding, holding its current state, and its history as
// FindingEventRecords. A parent's view includes its descendants' ledgers, never the reverse.

/// <summary>
/// A finding in a run's ledger, written again whenever it changes; the last write wins. <see cref="FindingId"/> is
/// <see cref="Fingerprints.LedgerId"/> of the run that first raised it; <see cref="Finding"/> is the report entry as last
/// raised. <see cref="RaisedRevision"/> is the work branch head when it was raised or last reopened (<c>tests_added</c>
/// compares against it); <see cref="StateRevision"/> the head when its state last changed (a re-raise compares the code
/// at the fingerprint against it). <see cref="Fixes"/> counts moves to <c>fixed</c>, <see cref="Reraises"/> re-raises,
/// <see cref="Reopens"/> re-raises that reopened it; <see cref="ReraisedUnchanged"/> is whether the latest re-raise found
/// the code unchanged.
/// </summary>
public sealed record FindingRecord(
    string RunId,
    string FindingId,
    string Fingerprint,
    ReportedFinding Finding,
    string Source,
    string? Model,
    string State,
    string? RaisedRevision,
    string? StateRevision,
    int Reraises,
    int Fixes,
    int Reopens,
    bool ReraisedUnchanged,
    DateTimeOffset UpdatedAt);

/// <summary>What a <see cref="FindingEventRecord"/> records.</summary>
public static class FindingEventKinds
{
    public const string Raised = "raised";
    public const string Reraised = "reraised";
    public const string Reopened = "reopened";

    /// <summary>A state change from a triage: <c>findings.triage</c>, or a person's decision.</summary>
    public const string Triaged = "triaged";
}

/// <summary>
/// One entry of a finding's history, appended: what happened, the state after it, who did it (a step, an external
/// source, or the authenticated person) and why, at which work branch revision, and for a re-raise whether the code at
/// the fingerprint had changed since the state last changed. <see cref="Key"/> makes the append idempotent: one entry
/// per run, finding and key, so a retried action adds nothing.
/// </summary>
public sealed record FindingEventRecord(
    string RunId,
    string FindingId,
    string Key,
    string Kind,
    string State,
    string Actor,
    string? Reason,
    string? StepId,
    string? Revision,
    bool? CodeChanged,
    DateTimeOffset At);

/// <summary>A run's findings ledger with its history, read together (<see cref="Queries.Ledger"/>).</summary>
public sealed record LedgerRecord(IReadOnlyList<FindingRecord> Findings, IReadOnlyList<FindingEventRecord> Events)
{
    /// <summary>
    /// How many events the ledger holds. Events are only appended, and each write is one batch with an event per finding it
    /// changes, so a later ledger has a higher version.
    /// </summary>
    public long Version => Events.Count;

    /// <summary>A finding's events, in order.</summary>
    public IEnumerable<FindingEventRecord> HistoryOf(FindingRecord finding) => Events.Where(e => e.RunId == finding.RunId && e.FindingId == finding.FindingId);
}

/// <summary>
/// An artifact a run's step produced (the evidence index): the step and execution, the name and declared type, the
/// reference, the engine action that made it (null for an agent step or decision), and whether its type is marked
/// evidence. One per run, step, execution and name, so a retried append adds nothing. A parent reads its completed
/// children's here (a trace across children).
/// </summary>
public sealed record ArtifactRecord(
    string RunId,
    string StepId,
    int Execution,
    string Name,
    string? Type,
    string Ref,
    string? Action,
    bool Evidence,
    DateTimeOffset At);

// People and steering.

/// <summary>
/// A run-time override, recorded by the API with the authenticated actor, its reason (null when none was given) and the
/// change, before it is delivered and again with the result, as answers are: appended, never replaced.
/// <see cref="Key"/> is the catalogue key the caller was authorised for (<c>Model.Overrides</c>), a <c>_protected</c>
/// or <c>_beyond</c> variant included; <see cref="Result"/> is <c>sent</c>, then the workflow's reply or
/// <c>refused: ...</c>, for people, and <see cref="State"/> how far it got (<see cref="DeliveryStates"/>; null on a
/// record written before it).
/// </summary>
public sealed record OverrideRecord(
    string RunId,
    string OverrideId,
    string Key,
    string Actor,
    string? Reason,
    string? StepId,
    IReadOnlyDictionary<string, string> Change,
    string Result,
    DateTimeOffset At,
    string? State = null);

/// <summary>
/// A notification sent, once per <see cref="NotificationEvents.Key"/>: the first write is kept, so a restarted sender
/// finds it and does not post again. <see cref="Thread"/> is the thread it was posted in; a root run's first message,
/// posted with none, is the thread its children reply in.
/// </summary>
public sealed record NotificationRecord(
    string Key,
    string RunId,
    string? StepId,
    string Event,
    MessageRef Message,
    MessageRef? Thread,
    DateTimeOffset At);

/// <summary>The states of a <see cref="SessionRecord"/>.</summary>
public static class SessionStatuses
{
    public const string Prepared = "prepared";
    public const string Submitted = "submitted";
    public const string Closed = "closed";
}

/// <summary>
/// An interactive session on a decision's wait, written again whenever it changes; the last write wins.
/// <see cref="Person"/> is the authenticated actor it is for. On submission, <see cref="SubmittedRevision"/> is the
/// exact commit imported and <see cref="Artifacts"/> the declared artifacts it produced, by name.
/// </summary>
public sealed record SessionRecord(
    string SessionId,
    string RunId,
    string WaitId,
    string StepId,
    string Person,
    string Repository,
    string Branch,
    string BaseRevision,
    string Status,
    string? SubmittedRevision,
    IReadOnlyDictionary<string, string>? Artifacts,
    DateTimeOffset At);

/// <summary>
/// A pre-submit check a session ran, by session and check id, the last write winning: the later step it stands for, the
/// commit, and <see cref="Inputs"/>, a digest of the task, tools and model it was given, which the later step's own run
/// must match. <see cref="Status"/> is <c>running</c>, <c>passed</c> or <c>failed</c>; <see cref="ResultRef"/> the
/// result artifact; <see cref="Detail"/> what the run's timeline says of its end, null while it runs and on a check
/// recorded before it.
/// </summary>
public sealed record SessionCheckRecord(
    string SessionId,
    string CheckId,
    string StepId,
    string Revision,
    string Inputs,
    string Status,
    string? ResultRef,
    DateTimeOffset At,
    string? Detail = null);

public sealed record RecordBatch(
    IReadOnlyList<RunRecord>? Runs = null,
    IReadOnlyList<WaitRecord>? Waits = null,
    IReadOnlyList<TimelineRecord>? Timeline = null,
    IReadOnlyList<AnswerRecord>? Answers = null,
    IReadOnlyList<LockRecord>? Locks = null,
    IReadOnlyList<AgentStepRecord>? AgentSteps = null,
    IReadOnlyList<ReportRecord>? Reports = null,
    IReadOnlyList<QuestionRecord>? Questions = null,
    IReadOnlyList<AgentEventRecord>? AgentEvents = null,
    IReadOnlyList<FindingRecord>? Findings = null,
    IReadOnlyList<FindingEventRecord>? FindingEvents = null,
    IReadOnlyList<ArtifactRecord>? Artifacts = null,
    IReadOnlyList<OverrideRecord>? Overrides = null,
    IReadOnlyList<NotificationRecord>? Notifications = null,
    IReadOnlyList<SessionRecord>? Sessions = null,
    IReadOnlyList<SessionCheckRecord>? SessionChecks = null,
    IReadOnlyList<StepStateRecord>? StepStates = null,
    IReadOnlyList<PullRequestRecord>? PullRequests = null,
    IReadOnlyList<RepositoryRecord>? Repositories = null,
    IReadOnlyList<ActivityRecord>? Activity = null);

/// <summary>
/// The record store (docs/06 section 3.12). Queries are named, not SQL; the catalogue is <see cref="Queries"/>.
/// </summary>
public interface IRecordStoreProvider : IProvider
{
    Task<ProviderResult<Unit>> AppendAsync(RecordBatch records, CancellationToken cancellationToken);

    Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken);
}

/// <summary>
/// The named queries every record store answers, with the record type each returns. Those of the run records that the list of
/// runs shows (<see cref="Waits"/>, <see cref="Timeline"/>, <see cref="Answers"/>, <see cref="Lock"/>, <see cref="Artifacts"/>,
/// <see cref="PullRequests"/>) take <c>run_ids</c> (<see cref="Many"/>) in place of <c>run_id</c>, for several runs in one query.
/// </summary>
public static class Queries
{
    /// <summary>The value of a parameter that names several, such as <c>run_ids</c>: a JSON array of text.</summary>
    public static string Many(IEnumerable<string> values) => System.Text.Json.JsonSerializer.Serialize(values);

    /// <summary><see cref="RunRecord"/>: the run named by <c>run_id</c>.</summary>
    public const string Run = "run";

    /// <summary><see cref="RunRecord"/>: every run, most recently updated first; <c>parent_run_id</c> narrows to one run's children.</summary>
    public const string Runs = "runs";

    /// <summary>
    /// <see cref="RunRecord"/>: every run of the run trees whose root is <c>starting</c> or <c>running</c>, most recently updated
    /// first. No parameters.
    /// </summary>
    public const string ActiveTrees = "active_trees";

    /// <summary>
    /// <see cref="RunRecord"/>: every run of a page of the other run trees, most recently updated first. The page is of their
    /// roots, most recently updated first: at most <c>limit</c> (up to 500) after the first <c>offset</c>.
    /// </summary>
    public const string FinishedTrees = "finished_trees";

    /// <summary><see cref="WaitRecord"/>: a run's waits; <c>open</c> = <c>true</c> narrows to open ones.</summary>
    public const string Waits = "waits";

    /// <summary><see cref="TimelineRecord"/>: a run's timeline in order; <c>after</c> skips entries up to that sequence number.</summary>
    public const string Timeline = "timeline";

    /// <summary><see cref="AnswerRecord"/>: a run's answers in order.</summary>
    public const string Answers = "answers";

    /// <summary><see cref="LockRecord"/>: a run's lock.</summary>
    public const string Lock = "lock";

    /// <summary><see cref="AgentStepRecord"/>: the agent step attempt named by <c>step_key</c>.</summary>
    public const string AgentStep = "agent_step";

    /// <summary><see cref="ReportRecord"/>: a step's report calls in order, by <c>step_key</c>.</summary>
    public const string Reports = "reports";

    /// <summary><see cref="QuestionRecord"/>: the question named by <c>question_id</c>.</summary>
    public const string Question = "question";

    /// <summary><see cref="QuestionRecord"/>: a step's questions, by <c>step_key</c>.</summary>
    public const string Questions = "questions";

    /// <summary><see cref="AgentEventRecord"/>: a step's events in order, by <c>step_key</c>.</summary>
    public const string AgentEvents = "agent_events";

    /// <summary>
    /// <see cref="ActivityRecord"/>: a step's live activity, by <c>run_id</c> and <c>step_id</c>; <c>execution</c> narrows to
    /// one execution. Ordered by execution, session, then sequence.
    /// </summary>
    public const string Activity = "activity";

    /// <summary>
    /// <see cref="FindingRecord"/>: the ledger view of the run named by <c>run_id</c>: its findings and every descendant
    /// run's (by <see cref="RunRecord.ParentRunId"/>), ordered by run id, then finding id.
    /// </summary>
    public const string Findings = "findings";

    /// <summary>
    /// <see cref="FindingEventRecord"/>: one finding's history in the order appended, by <c>run_id</c> (the finding's own run)
    /// and <c>finding_id</c>; without <c>finding_id</c>, every finding's of that run, in the order appended.
    /// </summary>
    public const string FindingEvents = "finding_events";

    /// <summary>
    /// <see cref="LedgerRecord"/>, always one: what <see cref="Findings"/> returns for the run named by <c>run_id</c>, with every
    /// event of the same runs in the order appended, both read as of one moment.
    /// </summary>
    public const string Ledger = "ledger";

    /// <summary>
    /// <see cref="ArtifactRecord"/>: the artifacts of the run named by <c>run_id</c> and of every descendant run, in
    /// the order appended; <c>run_ids</c> gives those runs' own.
    /// </summary>
    public const string Artifacts = "artifacts";

    /// <summary><see cref="OverrideRecord"/>: a run's overrides in the order appended, by <c>run_id</c>.</summary>
    public const string Overrides = "overrides";

    /// <summary><see cref="OverrideRecord"/>: every run's overrides with the key <c>key</c>, in the order appended.</summary>
    public const string OverridesByKey = "overrides_by_key";

    /// <summary><see cref="NotificationRecord"/>: the notification named by <c>key</c>, or none.</summary>
    public const string Notification = "notification";

    /// <summary><see cref="NotificationRecord"/>: a run's notifications in the order first written, by <c>run_id</c>.</summary>
    public const string Notifications = "notifications";

    /// <summary><see cref="SessionRecord"/>: the session named by <c>session_id</c>.</summary>
    public const string Session = "session";

    /// <summary><see cref="SessionRecord"/>: a run's sessions, by <c>run_id</c>, ordered by session id.</summary>
    public const string Sessions = "sessions";

    /// <summary><see cref="SessionCheckRecord"/>: a session's checks, by <c>session_id</c>, ordered by check id.</summary>
    public const string SessionChecks = "session_checks";

    /// <summary>
    /// <see cref="OpenWaitRecord"/>: every open wait of a run that is <c>starting</c> or <c>running</c>, with its run,
    /// oldest first, at most 500. No parameters.
    /// </summary>
    public const string OpenWaits = "open_waits";

    /// <summary><see cref="ChangeRecord"/>: the changes after the sequence <c>after</c>, ascending, at most <c>limit</c> (up to 500).</summary>
    public const string Changes = "changes";

    /// <summary><see cref="ChangeRecord"/>: the latest change, or none. No parameters.</summary>
    public const string LatestChange = "latest_change";

    /// <summary><see cref="StepStateRecord"/>: a run's step counters, by <c>run_id</c>, the last write per step, ordered by step id.</summary>
    public const string StepStates = "step_states";

    /// <summary>
    /// <see cref="PullRequestRecord"/>: a run's pull requests, by <c>run_id</c>, the last write per repository and
    /// number, ordered by repository, then number.
    /// </summary>
    public const string PullRequests = "pull_requests";

    /// <summary><see cref="RepositoryRecord"/>: every registered repository, the last write per name, ordered by name. No parameters.</summary>
    public const string Repositories = "repositories";

    /// <summary>
    /// <see cref="AnswerRecord"/>: the answers recorded with the actor <c>actor</c> across runs, newest first, at most
    /// <c>limit</c> (up to 500).
    /// </summary>
    public const string RecentAnswers = "recent_answers";
}
