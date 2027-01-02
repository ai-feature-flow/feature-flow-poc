using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Engine.Actions;

/// <summary>
/// The waiting actions. Each activity attempt reads once; while the condition is open it ends with
/// <see cref="ActionResult.Wait"/>, and Temporal retries it after the poll interval, so a wait holds no worker slot. The
/// time a wait began and the head it waits on are kept in the record store across those retries.
/// </summary>
static class Waiting
{
    /// <summary>The conclusions that pass. Anything else fails; a conclusion not known at all raises an intervention.</summary>
    static readonly HashSet<string> Passing = [Conclusions.Success, Conclusions.Neutral, Conclusions.Skipped];

    static readonly HashSet<string> KnownFailing =
        [Conclusions.Failure, Conclusions.Cancelled, Conclusions.TimedOut, Conclusions.ActionRequired, "startup_failure", "stale"];

    /// <summary>The completed checks that did not pass; an unknown conclusion stops the step for a person.</summary>
    internal static List<CheckRun> NotPassing(IEnumerable<CheckRun> checks)
    {
        var list = checks.ToList();
        if (list.FirstOrDefault(c => !Passing.Contains(c.Conclusion ?? "") && !KnownFailing.Contains(c.Conclusion ?? "")) is { } odd)
            throw ActionStop.CannotAnswer($"check {odd.Name} concluded '{odd.Conclusion ?? "(nothing)"}', which the engine does not know how to judge");
        return list.Where(c => !Passing.Contains(c.Conclusion!)).ToList();
    }

    /// <summary>
    /// <c>ci.checks</c>: waits for every check on the head, including late ones, for every check the target
    /// branch requires (its protection: the pull request's base, else the parent branch) and every <c>expected</c> name,
    /// so an early third-party check cannot read as "all passed". When the CI provider says CI is configured, it does not
    /// pass within <c>grace</c> (default 2 minutes) of starting to wait, so any check that appears in that window is waited
    /// for too. With no CI and no checks, it passes at once. A head that changes while waiting, or the timeout, raises an
    /// intervention. The evidence holds the log of each check that did not pass, for the agent that repairs it.
    /// </summary>
    public static async Task<ActionResult> ChecksAsync(ActionRun run)
    {
        var repo = run.Repository();
        var pr = run.PullRequest(repo);
        var state = pr is null ? null : ActionRun.Must(await run.CodeHost.GetPullRequestAsync(pr, run.Ct), "read the pull request");
        var head = state?.HeadRevision
                   ?? ActionRun.Must(await run.Vcs.ResolveAsync(repo, run.WorkReference, run.Ct), "read the work branch")
                   ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no work branch {run.Scope.WorkBranch} to check");
        var target = state?.Base ?? await run.ParentBranchAsync(repo);
        var waitedOn = (await run.RememberAsync("checks_head", () => Task.FromResult((head, new AgentEventData { Revision = head })))).Revision!;
        if (waitedOn != head)
            throw ActionStop.CannotAnswer($"the head of {(pr is null ? run.Scope.WorkBranch : ActionRun.Format(pr))} changed from "
                + $"{Revisions.Short(waitedOn)} to {Revisions.Short(head)} while its checks were awaited");
        var since = await run.SinceAsync();
        var elapsed = DateTimeOffset.UtcNow - since;
        var timeout = run.Duration("timeout", TimeSpan.FromHours(2));
        var grace = run.Duration("grace", DefaultGrace);
        var (pending, status, hasCi) = await ReadChecksAsync(run, repo, target, head, run.Strings("expected"), grace, elapsed);
        if (state is not null)
            await PullRequests.RecordAsync(run, state, status);
        if (pending.Count > 0)
        {
            if (elapsed > timeout)
                throw ActionStop.CannotAnswer($"the checks on {Revisions.Short(head)} did not finish within {timeout}: {string.Join("; ", pending)}");
            return ActionResult.Waiting(string.Join("; ", pending), run.Duration("poll_every", run.Options.PollInterval), run.Events);
        }

        var failed = NotPassing(status.Checks);
        var skipped = status.Checks.Count(c => c.Conclusion == Conclusions.Skipped);
        run.Events.Add(status.Checks.Count == 0
            ? hasCi
                ? $"{repo.FullName} has CI configured, but no check appeared on {Revisions.Short(head)} within {grace}"
                : $"{repo.FullName} has no CI and no checks on {Revisions.Short(head)}"
            : $"checks on {Revisions.Short(head)}: {string.Join(", ", status.Checks.Select(c => $"{c.Name} {c.Conclusion}"))}");
        var evidence = await run.PutJsonAsync(new CheckEvidence(repo.FullName, head, pr is null ? null : ActionRun.Format(pr), failed.Count == 0, skipped,
            status.Checks, failed.Count == 0 ? null : await ReadLogsAsync(run, repo, failed)));
        return run.Report(failed.Count == 0 ? "passed" : "failed", new Dictionary<string, object?> { ["skipped"] = (long)skipped }, evidence,
            status.Checks.Count > 0 ? null : hasCi ? "no check ran on this commit" : "no CI set up");
    }

    /// <summary>How much of a failed check's log its evidence keeps: the last lines, each cut to a length a tool can show.</summary>
    const int MaxLogLines = 1000, MaxLogLineLength = 2000;

    /// <summary>
    /// Each failed check's log, from the CI provider. An infrastructure error is retried, as any read is; a log that cannot
    /// be had (a third party's check, an expired log) is noted, and does not change the outcome.
    /// </summary>
    static async Task<List<CheckLog>> ReadLogsAsync(ActionRun run, RepoRef repo, IEnumerable<CheckRun> failed)
    {
        var logs = new List<CheckLog>();
        foreach (var check in failed)
        {
            run.Heartbeat();
            if (run.Optional<ICiProvider>("ci") is not { } ci)
            {
                logs.Add(new CheckLog(check.Name, 0, [], "no CI provider is configured"));
                continue;
            }

            var log = await ci.ReadLogAsync(repo, check, run.Ct);
            if (log.Error is { Class: not ProviderErrorClass.Infrastructure } error)
            {
                logs.Add(new CheckLog(check.Name, 0, [], $"{error.Reason}: {error.Message}"));
                continue;
            }

            var (omitted, lines) = await run.ReadTailAsync(ActionRun.Must(log, $"read the log of {check.Name}").Id, MaxLogLines, MaxLogLineLength);
            logs.Add(new CheckLog(check.Name, omitted, lines));
        }

        return logs;
    }

    static readonly TimeSpan DefaultGrace = TimeSpan.FromMinutes(2);

    /// <summary>What is still awaited on a head, the checks reported so far, and whether CI is configured for it.</summary>
    static async Task<(List<string> Pending, CheckStatus Status, bool HasCi)> ReadChecksAsync(ActionRun run, RepoRef repo, string target, string head,
        IReadOnlyList<string> expected, TimeSpan grace, TimeSpan elapsed)
    {
        var status = ActionRun.Must(await run.CodeHost.GetCheckStatusAsync(repo, head, run.Ct), "read the checks");
        var required = ActionRun.Must(await run.CodeHost.GetBranchProtectionAsync(repo, target, run.Ct), $"read the protection of {target}").RequiredChecks;
        bool Appeared(string name) => status.Checks.Any(c => c.Name == name);
        var pending = new List<string>();
        pending.AddRange(status.Checks.Where(c => c.State != CheckStates.Completed).Select(c => $"{c.Name} is {c.State}"));
        pending.AddRange(required.Where(r => !Appeared(r)).Select(r => $"check {r}, which {target} requires, has not appeared"));
        pending.AddRange(expected.Where(e => !Appeared(e) && !required.Contains(e)).Select(e => $"expected check {e} has not appeared"));
        var hasCi = run.Optional<ICiProvider>("ci") is { } ci && ActionRun.Must(await ci.HasCiAsync(repo, head, run.Ct), "read whether CI is configured");
        if (hasCi && elapsed < grace)
            pending.Add($"CI is configured, so the step waits {grace} for checks to appear");
        return (pending, status, hasCi);
    }

    /// <summary>
    /// <c>wait.condition</c>: one condition on the run's pull request (<c>approved</c>, <c>merged</c>,
    /// <c>mergeable</c>), its checks, or a tracker issue. <c>met</c>; <c>unmet</c> when the pull request is closed unmerged,
    /// changes are requested, the checks fail, or the issue is in one of the condition's <c>unmet</c> statuses; the checks
    /// are judged as <c>ci.checks</c> judges them, with its default grace. The timeout (default 7 days) raises an intervention.
    /// </summary>
    public static async Task<ActionResult> ConditionAsync(ActionRun run)
    {
        var timeout = run.Duration("timeout", TimeSpan.FromDays(7));
        var (outcome, waiting, elapsed) = run.Inputs.GetValueOrDefault("tracker") is { } tracker
            ? await TrackerConditionAsync(run, tracker)
            : await PullRequestConditionAsync(run);

        if (outcome is null)
        {
            if (elapsed > timeout)
                throw ActionStop.CannotAnswer($"wait.condition timed out after {timeout}: {waiting}");
            return ActionResult.Waiting(waiting, run.Duration("poll_every", run.Options.PollInterval), run.Events);
        }

        run.Events.Add(waiting);
        return run.Report(outcome);
    }

    /// <summary>
    /// <c>tracker: { issue, statuses, unmet }</c>: <c>met</c> when the issue's status is one of <c>statuses</c>, <c>unmet</c>
    /// when it is one of <c>unmet</c>, else waiting. The issue defaults to the run's tracker issue.
    /// </summary>
    static async Task<(string? Outcome, string Waiting, TimeSpan Elapsed)> TrackerConditionAsync(ActionRun run, object condition)
    {
        if (condition is not IReadOnlyDictionary<string, object?> map)
            throw ActionStop.CannotAnswer("wait.condition's tracker condition must be a map of issue, statuses and unmet");
        IReadOnlyList<string> Names(string key) => map.GetValueOrDefault(key) switch
        {
            null => [],
            string one => [one],
            IEnumerable<object?> many => many
                .Select(x => x as string ?? throw ActionStop.CannotAnswer($"wait.condition's tracker {key} must name statuses")).ToList(),
            _ => throw ActionStop.CannotAnswer($"wait.condition's tracker {key} must name statuses"),
        };
        var statuses = Names("statuses");
        var unmet = Names("unmet");
        if (statuses.Count == 0)
            throw ActionStop.CannotAnswer("wait.condition's tracker condition names no statuses to wait for");
        var issue = new IssueRef(map.GetValueOrDefault("issue") as string ?? run.Scope.TrackerIssue
            ?? throw ActionStop.CannotAnswer("wait.condition's tracker condition names no issue and the run has no tracker issue"));
        var tracker = run.Provider<ITrackerProvider>("tracker");
        var since = await run.SinceAsync();
        var read = ActionRun.Must(await tracker.GetIssueAsync(issue, run.Ct), $"read {issue.Key}");
        var outcome = statuses.Contains(read.Status) ? "met" : unmet.Contains(read.Status) ? "unmet" : null;
        var waiting = outcome is null
            ? $"waiting for {issue.Key} ({read.Status}) to be {string.Join(" or ", statuses)}"
            : $"{issue.Key} is {read.Status}";
        return (outcome, waiting, DateTimeOffset.UtcNow - since);
    }

    static async Task<(string? Outcome, string Waiting, TimeSpan Elapsed)> PullRequestConditionAsync(ActionRun run)
    {
        var repo = run.Repository();
        var pr = run.PullRequest(repo)
                 ?? throw ActionStop.CannotAnswer($"wait.condition waits on this run's pull request in {repo.FullName}, and it has opened none");
        var since = await run.SinceAsync();
        var elapsed = DateTimeOffset.UtcNow - since;
        var state = ActionRun.Must(await run.CodeHost.GetPullRequestAsync(pr, run.Ct), "read the pull request");
        var name = ActionRun.Format(pr);

        string? outcome;
        string waiting;
        if (run.String("pull_request") is { } wanted)
        {
            await PullRequests.RecordAsync(run, state);
            (outcome, waiting) = (wanted, state) switch
            {
                (_, { State: PullRequestStates.Closed }) => ("unmet", $"{name} was closed without merging"),
                (_, { State: PullRequestStates.Merged }) => ("met", $"{name} is merged"),
                ("approved", { ChangesRequestedBy.Count: > 0 }) => ("unmet", $"{string.Join(", ", state.ChangesRequestedBy)} requested changes on {name}"),
                ("approved", { ApprovedBy.Count: > 0 }) => ("met", $"{string.Join(", ", state.ApprovedBy)} approved {name}"),
                ("mergeable", { Mergeable: true }) => ("met", $"{name} is mergeable"),
                _ => ((string?)null, $"waiting for {name} to be {wanted}"),
            };
        }
        else
        {
            var (pending, status, _) = await ReadChecksAsync(run, repo, state.Base, state.HeadRevision, [], DefaultGrace, elapsed);
            await PullRequests.RecordAsync(run, state, status);
            var failed = NotPassing(status.Checks);
            (outcome, waiting) = pending.Count > 0 ? (null, string.Join("; ", pending))
                : failed.Count > 0 ? ("unmet", $"checks failed on {name}: {string.Join(", ", failed.Select(c => $"{c.Name} {c.Conclusion}"))}")
                : ("met", $"the checks on {name} passed");
        }

        return (outcome, waiting, elapsed);
    }
}
