using System.Globalization;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Engine.Actions;

/// <summary>What the findings actions and <c>scm.pull_request</c> write on a pull request: each decline's reason, and the review's summary.</summary>
static class FindingsComments
{
    static string DeclineBody(FindingRecord finding, string? reason)
    {
        var where = finding.Finding.Location.Symbol is { Length: > 0 } symbol
            ? $"`{finding.Finding.Location.File}` ({symbol})"
            : $"`{finding.Finding.Location.File}`";
        return $"**Finding {finding.FindingId} declined**: {finding.Finding.Title}\n\n{where}\n\n{reason}";
    }

    /// <summary>
    /// The declines the ledger holds for a repository, posted when its pull request opens or is updated, because findings
    /// may be triaged before it is open, unless the step says <c>post_declines: false</c>. Each is posted under the key of the triage that
    /// declined it, the key that triage posts under itself, so a decline is posted once whichever comes first. Only this
    /// run's own findings: a child's belong on its own pull request.
    /// </summary>
    internal static async Task PostLedgerDeclinesAsync(ActionRun run, RepoRef repo, PullRequestRef pr)
    {
        if (!run.Bool("post_declines", true))
            return;
        var runId = run.Call.Step.RunId;
        var ledger = await FindingsActions.LedgerAsync(run);
        var declined = ledger.Findings
            .Where(f => f.RunId == runId && f.State == FindingStates.Declined
                        && RepositoryNames.As(f.Finding.Location.Repository, [repo.FullName]) == repo.FullName);
        foreach (var finding in declined)
        {
            if (ledger.HistoryOf(finding).LastOrDefault(e => e.Kind == FindingEventKinds.Triaged && e.State == FindingStates.Declined) is not { } decline)
                continue;
            var comment = ActionRun.Must(
                await run.CodeHost.AddCommentAsync(pr, DeclineBody(finding, decline.Reason), $"{decline.Key}/{finding.FindingId}", run.Ct),
                "post a decline on the pull request");
            run.Events.Add($"the decline of {finding.FindingId} is posted on {ActionRun.Format(pr)} ({comment.Id})");
        }
    }

    /// <summary>
    /// The review's summary on a pull request, unless the step says <c>post_review: false</c>: each reviewer's current
    /// <c>findings_report</c> in this run (one per review branch: its latest), with its angle, verdict and what it checked
    /// (its <c>summary</c>), its findings and blocking findings, and the run's ledger as it stands. Keyed by the reports
    /// themselves, so a retry or a re-entry with the same reports posts nothing twice, and a later review pass posts a new
    /// comment. A reviewer's text is shown in code spans, never as Markdown. With no report there is nothing to post; the
    /// timeline says so.
    /// </summary>
    internal static async Task PostReviewSummaryAsync(ActionRun run, PullRequestRef pr)
    {
        if (!run.Bool("post_review", true))
            return;
        var reports = run.Scope.Artifacts.Where(a => a.Name == ReviewReportName && a.Action is null).OrderBy(a => a.StepId, StringComparer.Ordinal).ToList();
        if (reports.Count == 0)
        {
            run.Events.Add($"no review summary is posted on {ActionRun.Format(pr)}: this run holds no reviewer's {ReviewReportName}");
            return;
        }

        var read = new List<(ArtifactEntry Entry, FindingsReport? Report)>();
        foreach (var entry in reports)
        {
            FindingsReport? report;
            try
            {
                report = ArtifactShapes.ReadLibrary<FindingsReport>(await run.ReadTextAsync(entry.Ref), $"{entry.StepId}'s {ReviewReportName} {entry.Ref}");
            }
            catch (FormatException)
            {
                report = null;
            }

            read.Add((entry, report));
        }

        var runId = run.Call.Step.RunId;
        var ledger = (await FindingsActions.LedgerAsync(run)).Findings.Where(f => f.RunId == runId).ToList();
        var key = $"review/{run.WorkRunId}/{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", reports.Select(r => r.Ref).Order(StringComparer.Ordinal)))))[..16]}";
        var comment = ActionRun.Must(await run.CodeHost.AddCommentAsync(pr, ReviewSummaryBody(runId, read, ledger), key, run.Ct),
            "post the review summary on the pull request");
        run.Events.Add($"the review summary of {reports.Count} report(s) is posted on {ActionRun.Format(pr)} ({comment.Id})");
    }

    const string ReviewReportName = "findings_report";

    static string ReviewSummaryBody(string runId, IReadOnlyList<(ArtifactEntry Entry, FindingsReport? Report)> reports, IReadOnlyList<FindingRecord> ledger)
    {
        // On one line: a line break would end the table row or heading and let the rest be read as Markdown.
        string Angle((ArtifactEntry Entry, FindingsReport? Report) r) =>
            r.Report?.Angle is { Length: > 0 } angle ? angle.ReplaceLineEndings(" ") : r.Entry.StepId;
        var text = new System.Text.StringBuilder("## Feature Flow review\n\n| Angle | Findings | Blocking |\n|---|---|---|\n");
        foreach (var r in reports)
            text.Append($"| {Code(Angle(r)).Replace("|", "\\|", StringComparison.Ordinal)} | {Count(r.Report?.Findings.Count)} "
                + $"| {Count(r.Report?.Findings.Count(f => f.Blocking))} |\n");
        foreach (var r in reports)
        {
            text.Append($"\n### {Code(Angle(r))}\n\n");
            if (r.Report is null)
                text.Append("The report does not read.\n");
            else if (r.Report.Summary is not { } summary)
                text.Append("No verdict recorded.\n");
            else
            {
                foreach (var line in summary.Verdict.Split('\n').Where(l => l.Trim().Length > 0))
                    text.Append(Code(line.Trim())).Append("  \n");
                if (summary.Checked.Count > 0)
                    text.Append("\nChecked:\n\n")
                        .AppendJoin("", summary.Checked.Where(c => c.Trim().Length > 0).Select(c => $"- {Code(c.Trim().ReplaceLineEndings(" "))}\n"));
            }
        }

        long Tally(string state) => ledger.Count(f => f.State == state);
        text.Append($"\nLedger: {Tally(FindingStates.Open)} open ({ledger.Count(f => f.State == FindingStates.Open && f.Finding.Blocking)} blocking), "
                    + $"{Tally(FindingStates.Fixed)} fixed, {Tally(FindingStates.Declined)} declined, {Tally(FindingStates.Escalated)} escalated.\n\n"
                    + $"The full review is the review report of run {runId} in the Feature Flow console.");
        return text.ToString();
    }

    static string Count(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "?";

    /// <summary>Text as a Markdown code span, so a reviewer's words are shown as written and never read as Markdown or mentions.</summary>
    static string Code(string text)
    {
        var longest = 0;
        for (int i = 0, run = 0; i < text.Length; i++)
            longest = Math.Max(longest, run = text[i] == '`' ? run + 1 : 0);
        var fence = new string('`', longest + 1);
        return $"{fence} {text} {fence}";
    }

    /// <summary>
    /// A decline's reason on the pull request of the finding's repository, once per triage and finding (the comment's
    /// key). Before a pull request is open there is nowhere to post it; the timeline says so.
    /// </summary>
    internal static async Task PostDeclineAsync(ActionRun run, FindingRecord finding, TriageEntry entry)
    {
        var repo = new RepoRef(finding.Finding.Location.Repository);
        if (run.PullRequest(repo) is not { } pr)
        {
            run.Events.Add($"the decline of {finding.FindingId} is not posted: no pull request is open for {repo.FullName}");
            return;
        }

        var comment = ActionRun.Must(await run.CodeHost.AddCommentAsync(pr, DeclineBody(finding, entry.Reason), $"{run.Key}/{finding.FindingId}", run.Ct),
            "post a decline on the pull request");
        run.Events.Add($"the decline of {finding.FindingId} is posted on {ActionRun.Format(pr)} ({comment.Id})");
    }
}
