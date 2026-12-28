using FeatureFlow.Interpreter;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Engine.Actions;

/// <summary>The source control actions (docs/04 section 7). Every write names the revision it expects (LOG 107).</summary>
static class SourceControl
{
    /// <summary>
    /// <c>scm.catch_up</c> (section 7.1): merges the parent branch into the work branch. <c>updated</c> with <c>changed</c>
    /// false when the work branch already contained the parent (the 204 case); <c>conflict</c> lists the paths and pushes
    /// nothing. A work branch moved under the catch-up is read again, up to three times.
    /// </summary>
    public static async Task<ActionResult> CatchUpAsync(ActionRun run)
    {
        var repo = run.Repository();
        var parent = await run.ParentBranchAsync(repo);
        for (var tries = 1; ; tries++)
        {
            var head = await run.WorkHeadAsync(repo);
            var result = await run.Vcs.CatchUpAsync(repo, "refs/heads/" + parent, run.WorkReference, head,
                $"Merge {parent} into {run.Scope.WorkBranch}\n\nCaught up by Feature Flow for run {run.Call.Step.RunId}.", run.Ct);
            if (result is { Ok: false, Error.Reason: "base_moved" } && tries < 3)
            {
                run.Events.Add($"{run.Scope.WorkBranch} moved during the catch-up; reading it again");
                continue;
            }

            var caught = ActionRun.Must(result, "catch up with the parent branch");
            if (caught.Conflicted)
            {
                run.Events.Add($"catching {run.Scope.WorkBranch} up with {parent} at {Revisions.Short(caught.ParentRevision)} conflicts in: {string.Join(", ", caught.Conflicts)}");
                return run.Report("conflict");
            }

            run.Events.Add(caught.Changed
                ? $"caught {run.Scope.WorkBranch} up with {parent} at {Revisions.Short(caught.ParentRevision)}: now {Revisions.Short(caught.WorkRevision)}"
                : $"{run.Scope.WorkBranch} already contains {parent} at {Revisions.Short(caught.ParentRevision)}");
            return run.Report("updated", new Dictionary<string, object?> { ["changed"] = caught.Changed });
        }
    }

    /// <summary>
    /// <c>scm.pull_request</c> (section 7.2): opens the work branch's pull request into its parent branch, or updates the
    /// one this run opened. Its key is the run's and the repository's, so a re-entry or retry adopts it. With no
    /// <c>title</c> it is titled after the run's tracker issue (E1, <see cref="PullRequests.TitleAsync"/>). The pull request is
    /// read and recorded once open (A5). The declines the ledger already holds for the repository are posted on it (LOG 249),
    /// then the review's summary, once per review pass (E3, <see cref="FindingsActions.PostReviewSummaryAsync"/>).
    /// </summary>
    public static async Task<ActionResult> PullRequestAsync(ActionRun run)
    {
        var repo = run.Repository();
        var parent = await run.ParentBranchAsync(repo);
        await run.WorkHeadAsync(repo);
        var title = run.String("title") ?? await PullRequests.TitleAsync(run);
        var spec = new PullRequestSpec(title, run.String("body") ?? "", run.Scope.WorkBranch, parent, run.Bool("draft", false));
        var pr = ActionRun.Must(await run.CodeHost.OpenPullRequestAsync(repo, spec, $"{run.Call.Step.WorkRunId ?? run.Call.Step.RunId}/{repo.FullName}/pull_request", run.Ct), "open the pull request");
        run.Events.Add($"pull request {ActionRun.Format(pr)} from {run.Scope.WorkBranch} into {parent}");
        await PullRequests.RecordAsync(run, ActionRun.Must(await run.CodeHost.GetPullRequestAsync(pr, run.Ct), "read the pull request"));
        await FindingsActions.PostLedgerDeclinesAsync(run, repo, pr);
        await FindingsActions.PostReviewSummaryAsync(run, pr);
        return run.Report("ready", new Dictionary<string, object?> { ["pull_request"] = ActionRun.Format(pr) });
    }

    /// <summary>
    /// <c>scm.merge</c> (section 7.3). Evidence first: with <c>require_tested</c> and <c>require_checks</c> (both default on)
    /// a passing <c>test.run</c> and <c>ci.checks</c> result for the exact head must exist, else <c>checks_failed</c>. Then
    /// who decides: the engine merges without asking where the step's <c>engine_can_merge</c> and F1 let it
    /// (<see cref="MayMergeUnaskedAsync"/>), else once a person approves the step's <c>&lt;level&gt;.merge_action</c> decision,
    /// and then only the commit the decision named. It merges through the VCS's expected-revision path, so a parent that
    /// moved since the catch-up is <c>base_moved</c>; a change that already landed (DR18) or a person's merge on the code
    /// host is <c>merged</c>. A merge the code host refuses is not tried again until a person says so: they are asked, with the
    /// reason (<see cref="AskAsync"/>).
    /// </summary>
    public static async Task<ActionResult> MergeAsync(ActionRun run)
    {
        var repo = run.Repository();
        var target = await run.ParentBranchAsync(repo);
        var vcs = run.Vcs;
        var head = ActionRun.Must(await vcs.ResolveAsync(repo, run.WorkReference, run.Ct), "read the work branch")
                   ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no work branch {run.Scope.WorkBranch} to merge");
        await run.EventAsync(ActionRun.StartEvent, $"{repo.FullName} {head}");
        var pr = run.PullRequest(repo);
        var method = run.Bool("squash", false) ? MergeMethods.Squash : MergeMethods.Merge;
        var decision = run.Scope.Decision;
        // The commit the step's decision is about, and whether the engine has begun merging it.
        var asked = decision is null ? null : (await run.EventsAsync()).LastOrDefault(e => e.Kind is AskedEvent or MergingEvent);
        var state = pr is null ? null : await ReadAsync(run, pr);

        // Idempotency (section 7.3): a person's merge on the code host, or a merge this step already made, is merged.
        if (pr is not null && state is { State: PullRequestStates.Merged } merged)
        {
            NoteDecisionBypassed(run, pr, merged);
            return await RecordAsync(run, repo, target, method, merged.HeadRevision, null, merged.MergeRevision ?? "",
                merged.MergedBy ?? "unknown", ApproverOf(merged.HeadRevision), alreadyMerged: true, pr);
        }

        if (await MissingEvidenceAsync(run, repo, head) is { } missing)
        {
            run.Events.Add(missing);
            return run.Report("checks_failed");
        }

        // The engine closes the pull request itself after a squash, so one found closed once it began merging is not a person's no.
        var closed = state is { State: PullRequestStates.Closed } && asked?.Kind != MergingEvent;
        var approved = decision is { State: ActionDecisions.Approve };
        string? why = null;
        if (decision is null ? await MayMergeUnaskedAsync(run, repo, target) : approved && !closed && asked?.Detail == head)
        {
            if (approved)
                await run.EventAsync(MergingEvent, head);
            var targetRevision = ActionRun.Must(await vcs.ResolveAsync(repo, "refs/heads/" + target, run.Ct), "read the target branch")
                                 ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no branch {target} to merge into");
            var message = $"Merge {run.Scope.WorkBranch} into {target}\n\nMerged by Feature Flow for run {run.Call.Step.RunId}" +
                          (pr is null ? "." : $", pull request {ActionRun.Format(pr)}.");
            var landed = await vcs.MergeAsync(repo, head, "refs/heads/" + target, targetRevision, method, message,
                $"{run.Call.Step.RunId}/{run.Call.Step.StepId}", run.Ct);
            if (landed is { Ok: false, Error.Reason: "base_moved" })
            {
                run.Events.Add($"{target} moved since {run.Scope.WorkBranch} was caught up: {landed.Error.Message}");
                return run.Report("base_moved");
            }

            if (landed.Ok)
            {
                var result = landed.Value!;
                if (method == MergeMethods.Squash && pr is not null)
                    // The code host does not show a squash as merged: close the pull request with a link to the commit (section 7.3).
                    ActionRun.Must(await run.CodeHost.ClosePullRequestAsync(pr, $"Squashed into {target} as {result.Revision} by Feature Flow.", run.Ct), "close the pull request");
                if (pr is not null)
                    await ReadAsync(run, pr);
                return await RecordAsync(run, repo, target, result.Method, head, result.TargetBefore, result.Revision, EngineActor, ApproverOf(head), result.AlreadyMerged, pr);
            }

            if (landed.Error!.Class == ProviderErrorClass.Infrastructure)
                ActionRun.Must(landed, "merge");
            why = $"the code host refused the engine's merge ({landed.Error.Reason}: {landed.Error.Message})";
            run.Events.Add(why);
            why += pr is null ? "; " : $"; merge {ActionRun.Format(pr)} there, or answer here: ";
        }
        else if (approved && asked is not null && asked.Detail != head)
            why = $"the approval was for commit {Revisions.Short(asked.Detail)}, and {run.Scope.WorkBranch} has moved since; ";

        return await AskAsync(run, target, head, pr, closed, why);

        // Who approved merging this commit through the step's decision, if anyone did.
        string? ApproverOf(string revision) => decision is { State: ActionDecisions.Approve } && asked?.Detail == revision ? decision.Actor : null;
    }

    /// <summary>The identity the engine merges as, as the merge record names it.</summary>
    const string EngineActor = "feature-flow";

    /// <summary>The event recording the commit a <c>merge_action</c> decision asks about, which is the only one its approval merges.</summary>
    const string AskedEvent = "merge_asked";

    /// <summary>The event recording that the engine began merging the commit a person approved.</summary>
    const string MergingEvent = "merge_approved";

    /// <summary>
    /// Whether the engine may merge without asking a person: the step asks for that (<c>engine_can_merge</c>), and the target
    /// is not the default branch, read from the code host now (docs/09 section 3), or the organisation allows it there (F1).
    /// </summary>
    static async Task<bool> MayMergeUnaskedAsync(ActionRun run, RepoRef repo, string target)
    {
        if (!run.Bool("engine_can_merge", true))
            return false;
        var defaultBranch = ActionRun.Must(await run.CodeHost.GetDefaultBranchAsync(repo, run.Ct), "read the default branch");
        if (target != defaultBranch || Model.RepositoryPatterns.Any(run.Scope.EngineMayMerge, repo.FullName))
            return true;
        run.Events.Add($"F1 at merge time: {target} is {repo.FullName}'s default branch, where the organisation does not let the engine merge without asking; a person decides");
        return false;
    }

    /// <summary>Reads the run's pull request and records the read (A5), so each poll of an open decision records what changed.</summary>
    static async Task<PullRequestState> ReadAsync(ActionRun run, PullRequestRef pr)
    {
        var state = ActionRun.Must(await run.CodeHost.GetPullRequestAsync(pr, run.Ct), "read the pull request");
        await PullRequests.RecordAsync(run, state);
        return state;
    }

    /// <summary>Why the head may not merge for want of evidence (require_tested, require_checks), or null.</summary>
    static async Task<string?> MissingEvidenceAsync(ActionRun run, RepoRef repo, string head)
    {
        if (run.Bool("require_tested", true))
        {
            // docs/04 section 7.3: a passing test.run result; test.integration's does not count.
            var tests = await run.EvidenceAsync<TestEvidence>("test_results", "test.run");
            if (!tests.Any(t => t.Value.Repository == repo.FullName && t.Value.Revision == head && t.Value.Passed))
                return $"require_tested: no passing test.run result for {repo.FullName} at {Revisions.Short(head)}, the head being merged" +
                       (tests.Count == 0 ? "" : $" (results exist for {string.Join(", ", tests.Select(t => $"{t.Entry.StepId} at {Revisions.Short(t.Value.Revision)}{(t.Value.Passed ? "" : " failed")}"))})");
        }

        if (run.Bool("require_checks", true))
        {
            var checks = await run.EvidenceAsync<CheckEvidence>("check_results", "ci.checks");
            if (!checks.Any(c => c.Value.Repository == repo.FullName && c.Value.Revision == head && c.Value.Passed))
                return $"require_checks: no passing ci.checks result for {repo.FullName} at {Revisions.Short(head)}, the head being merged";
        }

        return null;
    }

    /// <summary>
    /// Asks a person to decide the merge (docs/04 section 4.5), through the step's <c>&lt;level&gt;.merge_action</c> decision,
    /// which the run opens when this returns <see cref="ActionResult.Decide"/>. It names the commit, and first
    /// <paramref name="why"/> an earlier try did not merge. While it is open the step reads the pull request every poll
    /// interval, holding no worker slot in between, so a merge or close on the code host ends the step and closes the decision.
    /// </summary>
    static async Task<ActionResult> AskAsync(ActionRun run, string target, string head, PullRequestRef? pr, bool closed, string? why)
    {
        if (pr is null)
            throw ActionStop.CannotAnswer($"{why}a person must decide the merge of {run.Scope.WorkBranch} into {target}, and this run has opened no pull request for it: open one with scm.pull_request first");
        if (closed)
        {
            run.Events.Add($"{ActionRun.Format(pr)} was closed without merging: declined");
            return run.Report("declined");
        }

        if (run.Scope.Decision is { State: StepDecision.Open } open)
            return ActionResult.Waiting($"waiting for {open.Type} on merging {ActionRun.Format(pr)} into {target}, or for a merge on the code host",
                run.Options.PollInterval, run.Events);
        await run.EventAsync(AskedEvent, head);
        return ActionResult.Decide($"{why}may {ActionRun.Format(pr)} be merged into {target} at commit {Revisions.Short(head)}? Approve and the engine merges that commit; reject to decline", run.Events);
    }

    /// <summary>
    /// A merge on the code host while the step's decision was open (LOG 341): accepted, and the timeline says who merged and
    /// that the decision was not given through Feature Flow. Branch protection on the code host governed that merge.
    /// </summary>
    static void NoteDecisionBypassed(ActionRun run, PullRequestRef pr, PullRequestState merged)
    {
        if (run.Scope.Decision is { State: StepDecision.Open } decision)
            run.Events.Add($"{merged.MergedBy ?? "an unknown code host user"} merged {ActionRun.Format(pr)} on the code host before {decision.Type} was answered: " +
                           "the decision was not given through Feature Flow");
    }

    static async Task<ActionResult> RecordAsync(ActionRun run, RepoRef repo, string target, string method, string head, string? before, string revision,
        string mergedBy, string? approvedBy, bool alreadyMerged, PullRequestRef? pr)
    {
        var record = new MergeEvidence(repo.FullName, target, method, head, before, revision, mergedBy, alreadyMerged, pr is null ? null : ActionRun.Format(pr), approvedBy);
        run.Events.Add($"merged {Revisions.Short(head)} into {target} as {Revisions.Short(revision)} ({method}, by {mergedBy}{(approvedBy is null ? "" : $", approved by {approvedBy}")}{(alreadyMerged ? ", already merged" : "")})");
        return run.Report("merged", evidence: await run.PutJsonAsync(record));
    }

    /// <summary>
    /// <c>scm.revert</c> (section 7.4): opens a pull request reverting a merge of this run, by default its own pull
    /// request in the step's repository. Merging the revert is a separate <c>scm.merge</c>.
    /// </summary>
    public static async Task<ActionResult> RevertAsync(ActionRun run)
    {
        var repo = run.Repository();
        var pr = (run.String("pull_request") is { } named ? ActionRun.ParsePullRequest(named) : run.PullRequest(repo))
                 ?? throw ActionStop.CannotAnswer($"scm.revert names no pull request, and this run opened none in {repo.FullName}");
        var revert = ActionRun.Must(await run.CodeHost.CreateRevertPullRequestAsync(pr, $"{run.Call.Step.RunId}/{run.Call.Step.StepId}/revert", run.Ct),
            "open the revert pull request");
        run.Events.Add($"opened {ActionRun.Format(revert)}, reverting {ActionRun.Format(pr)}");
        // delivery.report reads it: a merge whose revert merged, or is open, is not delivered.
        return run.Report("opened", evidence: await run.PutJsonAsync(new RevertEvidence(repo.FullName, ActionRun.Format(pr), ActionRun.Format(revert))));
    }
}

static class StepCallExtensions
{
    /// <summary>The template's name without its library, for titles.</summary>
    public static string Template(this StepCall call) => call.Step.Template;
}
