using System.Text.Json.Serialization;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Engine.Actions;

/// <summary>
/// An artifact the run holds now: the step and name it was produced under, its declared type, its reference, the
/// engine action that produced it (null for an agent step or decision), and whether its type is marked
/// <c>evidence: true</c> (only engine actions may produce such types, so an agent cannot make its own evidence). Of several of one name, the step reads the
/// one of lowest <see cref="Rank"/>, which the workflow's rule gave it (<see cref="ActionScope.Latest"/>). <see cref="AnsweredBy"/>
/// is the person whose answer to a decision gave it, as the API authenticated them, or null.
/// </summary>
public sealed record ArtifactEntry(string StepId, string Name, string? Type, string Ref, string? Action = null, bool Evidence = false, int Rank = 0,
    string? AnsweredBy = null);

/// <summary>
/// What an engine action knows of its run beyond its inputs, as the workflow computed it when the step started: the
/// run's repositories and the step's own, the work branch, a child run's parent branch (null: the repository's
/// default branch, read from the code host), the artifacts the run holds (evidence for <c>scm.merge</c>, the baseline
/// for <c>analysis.run</c>), the pull requests its <c>scm.pull_request</c> steps opened, the repositories whose default
/// branch the organisation lets the engine merge into, as fixed at
/// run start, and the artifacts the step consumes, by the name the step sees them under
/// (<c>requirements</c>, <c>parent/requirements</c>, <c>child/ticket_a/summary</c>), resolved as the workflow resolves an agent
/// step's (a subject from this run that is not among them is its latest of the name); the run's tracker issue
/// (<c>run.tracker_issue</c>), if it has one; and the keys of every artifact the step declares it consumes, resolved or not
/// (<see cref="Declared"/>), so an action can tell a declared optional artifact that does not exist from one the step never
/// consumes; and the run's library lock, so <c>artifact.import</c> checks a typed file against the run's
/// version of its type (null, as in <see cref="None"/>: not checked); and the decision the step raised in this execution
/// (<see cref="Decision"/>, <c>scm.merge</c>'s <c>&lt;level&gt;.merge_action</c>), null when it raised none.
/// </summary>
public sealed record ActionScope(
    IReadOnlyList<string> Repositories,
    string? Repository,
    string WorkBranch,
    string? ParentBranch,
    IReadOnlyList<ArtifactEntry> Artifacts,
    IReadOnlyList<string> PullRequests,
    IReadOnlyList<string> EngineMayMerge,
    IReadOnlyDictionary<string, string>? Consumed = null,
    string? TrackerIssue = null,
    IReadOnlyList<string>? Declared = null,
    string? LockRef = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StepDecision? Decision = null)
{
    public static readonly ActionScope None = new([], null, "", null, [], [], []);

    /// <summary>The artifact of a name the step reads, as the workflow resolves <c>consumes</c>.</summary>
    public ArtifactEntry? Latest(string name) => Artifacts.Where(a => a.Name == name).MinBy(a => a.Rank);
}

/// <summary>
/// The latest decision an action raised in its execution: its type, and <see cref="State"/>,
/// <c>open</c> while no one has answered it, else the answer (<c>approve</c> or <c>merge_anyway</c>; any other ends the step) and the
/// <see cref="Actor"/> who gave it, as the API authenticated them.
/// </summary>
public sealed record StepDecision(string Type, string State, string? Actor = null)
{
    public const string Open = "open";
}

/// <summary>
/// How an action ended. <see cref="Wait"/> means its condition is not yet met: the activity fails retryably with
/// <see cref="Delay"/> as the next retry's delay, so a wait holds no worker slot between reads.
/// </summary>
public sealed record ActionResult(string Kind, StepReport? Report, string? Reason, TimeSpan Delay, IReadOnlyList<string> Events)
{
    public const string Wait = "wait";

    public static ActionResult Reported(StepReport report, IReadOnlyList<string> events) => new(StepOutcome.Reported, report, null, TimeSpan.Zero, events);

    public static ActionResult Failed(string reason, IReadOnlyList<string> events) => new(StepOutcome.WorkFailed, null, reason, TimeSpan.Zero, events);

    public static ActionResult CannotAnswer(string reason, IReadOnlyList<string> events) => new(StepOutcome.CannotAnswer, null, reason, TimeSpan.Zero, events);

    public static ActionResult Waiting(string reason, TimeSpan delay, IReadOnlyList<string> events) => new(Wait, null, reason, delay, events);

    /// <summary>
    /// The run must open the step's decision first (<see cref="StepOutcome.Decide"/>), with <paramref name="choices"/> where
    /// they are not the usual ones.
    /// </summary>
    public static ActionResult Decide(string reason, IReadOnlyList<string> events, IReadOnlyList<string>? choices = null) =>
        new(StepOutcome.Decide, null, reason, TimeSpan.Zero, events) { Choices = choices };

    /// <summary>The choices of the decision to open (<see cref="StepOutcome.Choices"/>).</summary>
    public IReadOnlyList<string>? Choices { get; init; }

    /// <summary>The <c>findings</c> namespace after a findings action (<see cref="StepOutcome.Findings"/>).</summary>
    public IReadOnlyDictionary<string, long>? Findings { get; init; }

    /// <summary>The ledger version the counts were read at (<see cref="StepOutcome.FindingsVersion"/>).</summary>
    public long FindingsVersion { get; init; }

    public StepOutcome ToOutcome() => new(Kind, Report, Reason, Events) { Findings = Findings, FindingsVersion = FindingsVersion, Choices = Choices };
}

/// <summary>An infrastructure failure inside an action: the activity is retried and no attempt is used.</summary>
public sealed class ActionInfrastructureException(string message) : Exception(message);
