using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentActivities;

namespace FeatureFlow.Engine.Agent;

sealed partial class Run
{
    /// <summary>
    /// Commits leftovers, checks a read-only role committed nothing, pushes, checks no
    /// reported artifact was committed, moves the work branch once, copies the artifacts out, publishes the engine's
    /// outputs, and removes the sandbox.
    /// </summary>
    async Task<StepOutcome> FinishAsync(StepReport report)
    {
        if (settings.WriteAccess != "none")
        {
            if (Must(await vcs.IsDirtyAsync(copy, ct), "read the checkout's state"))
            {
                var committed = Must(await vcs.CommitAllAsync(copy, $"Uncommitted changes left by {call.Step.StepId}", ct), "commit leftovers");
                events.Add($"committed leftovers as {Revisions.Short(committed ?? "")}");
            }
        }

        var head = Must(await vcs.GetRevisionAsync(copy, ct), "read the checkout's revision");
        if (Writes && head != startRevision && manifest is { AfterChanges.Count: > 0 })
        {
            // docs/04 section 3.1, step 6: the step committed, so the manifest's after_changes commands run, and what
            // they change is committed as part of the step.
            await ManifestCommandsAsync(manifest.AfterChanges, "after_changes");
            if (Must(await vcs.CommitAllAsync(copy, $"Changes by after_changes for {call.Step.StepId}", ct), "commit after_changes") is { } formatted)
            {
                events.Add($"committed after_changes as {Revisions.Short(formatted)}");
                head = formatted;
            }
        }

        if (settings.WriteAccess == "none" && head != startRevision)
            throw new StepWorkException("a role with no write access committed: nothing it changed is kept");
        await PushCommitsAsync();
        if (Writes && head != startRevision)
            await RefuseCommittedArtifactsAsync(head);

        // The artifacts were copied out and checked when the report was taken (CheckArtifactsAsync): the output folder is not read again.
        var artifacts = new Dictionary<string, string>(report.Artifacts, StringComparer.Ordinal);
        foreach (var (name, reference) in artifacts)
            events.Add($"artifact {name}: {reference}");

        var outputs = report.Outputs.ToDictionary(kv => kv.Key, kv => kv.Value);
        var commits = head == startRevision ? 0 : Must(await vcs.CountCommitsAsync(copy, startRevision, head, ct), "count the step's commits");
        var changed = Must(await vcs.ChangedFilesAsync(copy, baseline, head, ct), "list the changed files");
        var stepEvents = await EventsAsync();
        var opened = stepEvents.Where(e => e.Kind == "hook_post_tool_use").Select(e => e.Data?.File).OfType<string>().Select(Relative).ToHashSet(StringComparer.Ordinal);
        var hooked = stepEvents.Any(e => e.Kind == "hook_pre_tool_use");
        if (call.Contract.OutputTypes.ContainsKey("commits"))
            outputs["commits"] = commits.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (call.Contract.OutputTypes.ContainsKey("changed_files_unread"))
            outputs["changed_files_unread"] = changed.Count(f => !opened.Contains(f)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (call.Contract.OutputTypes.ContainsKey("coverage_known"))
            outputs["coverage_known"] = hooked ? "true" : "false";
        events.Add($"engine outputs: commits={commits} changed_files_unread={changed.Count(f => !opened.Contains(f))} coverage_known={(hooked ? "true" : "false")}");

        if (Writes && head != startRevision)
        {
            // The work branch moves once, to the final commit (docs/04 section 3.1, step 7), and only forward: the
            // final commit must build on the branch as the step found it (LOG 96).
            if (!Must(await vcs.DescendsFromAsync(repo, head, startRevision, ct), "compare the final commit with the work branch"))
                throw new StepWorkException($"the final commit {Revisions.Short(head)} does not build on {workBranch} at {Revisions.Short(startRevision)}; the branch is not moved");
            Must(await vcs.PushAsync(repo, $"refs/heads/{workBranch}", head, null, startRevision, ct), "move the work branch");
            events.Add($"moved {workBranch} to {Revisions.Short(head)}");
            await EventAsync("moved", $"{workBranch} to {head}");
        }

        // The sandbox client's log of its calls to the engine, kept for diagnosis (reconnections, held hooks).
        if (await sandboxes.CopyOutAsync(sandbox, "/ff/state/client.jsonl", ct) is { Ok: true } log)
            events.Add($"sandbox client log: {log.Value!.Id}");
        await sandboxes.DisposeAsync(sandbox, CancellationToken.None);
        return new StepOutcome(StepOutcome.Reported, report with { Outputs = outputs, Artifacts = artifacts }, null, events);
    }

    string Relative(string path) => path.StartsWith(paths.Checkout + "/", StringComparison.Ordinal) ? path[(paths.Checkout.Length + 1)..] : path;

    /// <summary>
    /// An artifact lives only in the output folder (LOG 514). The attempt fails when the step's net change since it started
    /// (the agent's commits, the sandbox <c>checkpoint</c> tool's and the engine's leftover commit alike) writes a file at
    /// the checkout-relative path of an artifact it reported: <c>claims.yaml</c> committed at the checkout's root. Its
    /// commits stay on the hidden reference, so the next attempt removes the file. A path counts only if the work branch
    /// changed it from where it now parts from its parent, so a file brought in by merging the parent is not the step's, and
    /// only if it is a file at the step's final commit, so a step that deletes one is not refused.
    /// </summary>
    async Task RefuseCommittedArtifactsAsync(string head)
    {
        var reported = reportedPaths.Values.Select(p => p.StartsWith("./", StringComparison.Ordinal) ? p[2..] : p).ToHashSet(StringComparer.Ordinal);
        var changed = Must(await vcs.ChangedFilesAsync(copy, startRevision, head, ct), "list the step's changed files").Where(reported.Contains).ToList();
        if (changed.Count == 0)
            return;
        var parentHead = Must(await vcs.ResolveAsync(repo, $"refs/heads/{parentBranch}", ct), "read the parent branch");
        if (parentHead is not null && Must(await vcs.MergeBaseAsync(repo, head, parentHead, ct), "find where the step's commit parts from its parent") is { } parts)
            changed = changed.Intersect(Must(await vcs.ChangedFilesAsync(copy, parts, head, ct), "list the work branch's changed files")).ToList();
        var written = Must(await vcs.FilesAtAsync(copy, head, changed, ct), "read the step's final commit");
        if (written.Count > 0)
            throw new StepWorkException($"the step's commits add {string.Join(", ", written)} to the checkout, which it also reported as an artifact; " +
                                        $"artifacts live only in the output folder {paths.Output} and are never committed: remove {(written.Count == 1 ? "it" : "them")} from the branch");
    }
}
