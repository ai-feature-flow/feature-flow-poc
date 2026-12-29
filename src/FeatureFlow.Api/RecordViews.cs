using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Providers.Abstractions;
using static FeatureFlow.Api.ApiHttp;
using RunView = FeatureFlow.Api.Contracts.RunView;

namespace FeatureFlow.Api;

/// <summary>Store records are not responses: each is mapped here to the view the API answers with.</summary>
static class RecordViews
{
    public static RunSummary SummaryOf(RunRecord r) => SummaryOf(r, null);

    /// <summary>
    /// A run in a list, with its pull requests and, for the root of an active tree, the tree's current steps, waits
    /// needing the caller and running steps.
    /// </summary>
    public static RunSummary SummaryOf(RunRecord r, IReadOnlyList<PullRequestLink>? pullRequests, IReadOnlyList<CurrentStep>? current = null,
        int needsYou = 0, int running = 0) =>
        new(r.RunId, r.ParentRunId, r.Template, r.Status, r.Requester, r.Repositories, r.DryRun, r.UpdatedAt,
            r.Level, r.ParentStepId, TrackerIssueOf(r), r.TrackerTitle, r.StartedAt, pullRequests, current, needsYou, running);

    public static RunView ViewOf(RunRecord r) => ViewOf(r, null);

    public static RunView ViewOf(RunRecord r, IReadOnlyList<PullRequestLink>? pullRequests) =>
        new(r.RunId, r.ParentRunId, r.Template, r.Status, r.Requester, r.Repositories, r.DryRun, r.UpdatedAt, r.Detail,
            r.Level, r.ParentStepId, TrackerIssueOf(r), r.TrackerTitle, r.StartedAt, pullRequests, r.RestartedFrom);

    /// <summary>The run's tracker issue, with its title and link where they were read; null for a run started for none.</summary>
    public static TrackerIssueView? TrackerIssueOf(RunRecord r) => r.TrackerIssue is { } key ? new TrackerIssueView(key, r.TrackerTitle, r.TrackerUrl) : null;

    public static TimelineEntry EntryOf(TimelineRecord t) => new(t.Sequence, t.Kind, t.StepId, t.Detail, t.At);

    /// <summary>The answer a person gave, as recorded (JSON <see cref="AnswerArgs"/>), or null for text that is not one (an abort's reason).</summary>
    public static AnswerArgs? ArgsOf(string recorded)
    {
        try
        {
            return JsonSerializer.Deserialize<AnswerArgs>(recorded, Stored);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What an answer chose: its outcome, else its action (an intervention's recovery, a patch approval's).</summary>
    public static string ChoiceOf(AnswerArgs args) => args.Outcome ?? args.Action ?? "";

    /// <summary>An answer record as history shows it; an abort's text is its reason.</summary>
    public static AnswerView AnswerViewOf(AnswerRecord a) =>
        a.WaitId == "abort" ? new AnswerView(a.WaitId, a.Actor, "abort", a.Reason ?? a.Answer, a.Result, a.At)
        : ArgsOf(a.Answer) is { } args ? new AnswerView(a.WaitId, a.Actor, ChoiceOf(args), a.Reason ?? args.Reason, a.Result, a.At)
        : new AnswerView(a.WaitId, a.Actor, "", a.Reason, a.Result, a.At);

    public static OverrideView OverrideViewOf(OverrideRecord o) => new(o.OverrideId, o.Key, o.Actor, o.Reason, o.StepId, o.Change, o.Result, o.At);

    /// <summary>A pull request as the run last read it, as the API shows it: files and checks empty where that read had none.</summary>
    public static PullRequestView PullRequestViewOf(PullRequestRecord r)
    {
        var s = r.State;
        return new PullRequestView(r.Repository, r.Number, s.Url, s.Title, s.State, s.Draft, s.Mergeable, s.MergeableState, s.Head, s.HeadRevision, s.Base,
            s.Additions, s.Deletions, s.ChangedFiles, (r.Files ?? []).Select(f => new PullRequestFileView(f.Path, f.Status, f.Additions, f.Deletions)).ToList(),
            (r.Checks?.Checks ?? []).Select(c => new CheckView(c.Name, c.State, c.Conclusion, c.Url)).ToList(), s.ApprovedBy,
            s.ChangesRequestedBy, r.StepId, r.ReadAt);
    }

    /// <summary>A pull request as a link: where, its URL and state.</summary>
    public static PullRequestLink PullRequestLinkOf(PullRequestRecord r) => new(r.Repository, r.Number, r.State.Url, r.State.State);

    public static ArtifactView ArtifactViewOf(ArtifactRecord a) =>
        new(a.StepId, a.Execution, a.Name, a.Type, a.Ref, a.Action, a.Evidence, ArtifactKindOf(a), a.At);

    /// <summary>What an indexed artifact is, from the names the engine gives what it indexes (<see cref="ArtifactNames"/>).</summary>
    static ArtifactKind ArtifactKindOf(ArtifactRecord a) => a switch
    {
        { StepId: "", Name: ArtifactNames.PlanRevision } => ArtifactKind.PlanRevision,
        _ when a.Name.StartsWith(ArtifactNames.TranscriptType + ":", StringComparison.Ordinal) => ArtifactKind.Transcript,
        _ when a.Name.StartsWith(ArtifactNames.PromptType + ":", StringComparison.Ordinal) => ArtifactKind.Prompt,
        { Evidence: true } => ArtifactKind.Evidence,
        _ => ArtifactKind.Artifact,
    };
}
