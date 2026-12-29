using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using static FeatureFlow.Engine.Agent.AgentStep;

namespace FeatureFlow.Engine.Agent;

/// <summary>Publishes a reported step's work: its commits to the work branch, and the engine's outputs.</summary>
/// <param name="step">The step.</param>
/// <param name="checkout">The checkout the agent worked in.</param>
/// <param name="pushCommits">Pushes the checkout's new commits to the hidden reference.</param>
internal sealed class StepPublishing(AgentStep step, StepCheckout checkout, Func<Task> pushCommits)
{
    readonly StepCall call = step.Call;
    readonly AgentStepSettings settings = step.Settings;
    readonly AgentPaths paths = step.Paths;
    readonly RepoRef repo = step.Repo;
    readonly string workBranch = step.WorkBranch;
    readonly IVcsProvider vcs = step.Vcs;
    readonly List<string> events = step.Events;
    readonly CancellationToken ct = step.Token;
    readonly WorkingCopyRef copy = checkout.Copy;
    readonly string startRevision = checkout.StartRevision;

    /// <summary>
    /// Commits leftovers, checks a read-only role committed nothing, pushes, checks no reported artifact was committed,
    /// and moves the work branch once. Returns the step's outcome with the engine's outputs.
    /// </summary>
    public async Task<StepOutcome> PublishAsync(CollectedReport collected)
    {
        var report = collected.Report;
        if (settings.WriteAccess != "none")
        {
            if (Must(await vcs.IsDirtyAsync(copy, ct), "read the checkout's state"))
            {
                var committed = Must(await vcs.CommitAllAsync(copy, $"Uncommitted changes left by {call.Step.StepId}", ct), "commit leftovers");
                events.Add($"committed leftovers as {Revisions.Short(committed ?? "")}");
            }
        }

        var head = Must(await vcs.GetRevisionAsync(copy, ct), "read the checkout's revision");
        if (step.Writes && head != startRevision && checkout.Manifest is { AfterChanges.Count: > 0 } manifest)
        {
            // The step committed, so the manifest's after_changes commands run, and what
            // they change is committed as part of the step.
            await step.ManifestCommandsAsync(copy.Sandbox, manifest.AfterChanges, "after_changes");
            if (Must(await vcs.CommitAllAsync(copy, $"Changes by after_changes for {call.Step.StepId}", ct), "commit after_changes") is { } formatted)
            {
                events.Add($"committed after_changes as {Revisions.Short(formatted)}");
                head = formatted;
            }
        }

        if (settings.WriteAccess == "none" && head != startRevision)
            throw new StepWorkException("a role with no write access committed: nothing it changed is kept");
        await pushCommits();
        if (step.Writes && head != startRevision)
            await RefuseCommittedArtifactsAsync(head, collected.Paths);

        // The artifacts were copied out and checked when the report was taken (StepCollection): the output folder is not read again.
        var artifacts = new Dictionary<string, string>(report.Artifacts, StringComparer.Ordinal);
        foreach (var (name, reference) in artifacts)
            events.Add($"artifact {name}: {reference}");

        var outputs = report.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value);
        var commits = head == startRevision ? 0 : Must(await vcs.CountCommitsAsync(copy, startRevision, head, ct), "count the step's commits");
        var changed = Must(await vcs.ChangedFilesAsync(copy, checkout.Baseline, head, ct), "list the changed files");
        var stepEvents = await step.EventsAsync();
        var opened = stepEvents.Where(e => e.Kind == "hook_post_tool_use").Select(e => e.Data?.File).OfType<string>().Select(Relative)
            .ToHashSet(StringComparer.Ordinal);
        var hooked = stepEvents.Any(e => e.Kind == "hook_pre_tool_use");
        if (call.Contract.OutputTypes.ContainsKey("commits"))
            outputs["commits"] = commits.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (call.Contract.OutputTypes.ContainsKey("changed_files_unread"))
            outputs["changed_files_unread"] = changed.Count(f => !opened.Contains(f)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (call.Contract.OutputTypes.ContainsKey("coverage_known"))
            outputs["coverage_known"] = hooked ? "true" : "false";
        events.Add($"engine outputs: commits={commits} changed_files_unread={changed.Count(f => !opened.Contains(f))} "
            + $"coverage_known={(hooked ? "true" : "false")}");

        if (step.Writes && head != startRevision)
        {
            // The work branch moves once, to the final commit, and only forward: the
            // final commit must build on the branch as the step found it.
            if (!Must(await vcs.DescendsFromAsync(repo, head, startRevision, ct), "compare the final commit with the work branch"))
                throw new StepWorkException($"the final commit {Revisions.Short(head)} does not build on {workBranch} at {Revisions.Short(startRevision)}; "
                    + "the branch is not moved");
            Must(await vcs.PushAsync(repo, $"refs/heads/{workBranch}", head, null, startRevision, ct), "move the work branch");
            events.Add($"moved {workBranch} to {Revisions.Short(head)}");
            await step.EventAsync("moved", $"{workBranch} to {head}");
        }

        return new StepOutcome(StepOutcome.Reported, report with { Outputs = outputs, Artifacts = artifacts }, null, events);
    }

    string Relative(string path) => path.StartsWith(paths.Checkout + "/", StringComparison.Ordinal) ? path[(paths.Checkout.Length + 1)..] : path;

    /// <summary>
    /// An artifact lives only in the output folder. The attempt fails when the step's net change since it started
    /// (the agent's commits, the sandbox <c>checkpoint</c> tool's and the engine's leftover commit alike) writes a file at
    /// the checkout-relative path of an artifact it reported: <c>claims.yaml</c> committed at the checkout's root. Its
    /// commits stay on the hidden reference, so the next attempt removes the file. A path counts only if the work branch
    /// changed it from where it now parts from its parent, so a file brought in by merging the parent is not the step's, and
    /// only if it is a file at the step's final commit, so a step that deletes one is not refused.
    /// </summary>
    async Task RefuseCommittedArtifactsAsync(string head, IReadOnlyDictionary<string, string> reportedPaths)
    {
        var reported = reportedPaths.Values.Select(p => p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p).ToHashSet(StringComparer.Ordinal);
        var changed = Must(await vcs.ChangedFilesAsync(copy, startRevision, head, ct), "list the step's changed files").Where(reported.Contains).ToList();
        if (changed.Count == 0)
            return;
        var parentHead = Must(await vcs.ResolveAsync(repo, $"refs/heads/{checkout.ParentBranch}", ct), "read the parent branch");
        if (parentHead is not null
            && Must(await vcs.MergeBaseAsync(repo, head, parentHead, ct), "find where the step's commit parts from its parent") is { } parts)
            changed = changed.Intersect(Must(await vcs.ChangedFilesAsync(copy, parts, head, ct), "list the work branch's changed files")).ToList();
        var written = Must(await vcs.FilesAtAsync(copy, head, changed, ct), "read the step's final commit");
        if (written.Count > 0)
            throw new StepWorkException($"the step's commits add {string.Join(", ", written)} to the checkout, which it also reported as an artifact; " +
                                        $"artifacts live only in the output folder {paths.Output} and are never committed: " +
                                        $"remove {(written.Count == 1 ? "it" : "them")} from the branch");
    }
}
