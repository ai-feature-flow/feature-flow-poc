using System.Text;
using System.Text.Json;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentStep;

namespace FeatureFlow.Engine.Agent;

/// <summary>What the workspace prepared, fixed for the attempt.</summary>
/// <param name="Copy">The checkout in the sandbox.</param>
/// <param name="ParentBranch">The branch the work branch parts from.</param>
/// <param name="Baseline">Where the work branch parts from its parent.</param>
/// <param name="StartRevision">The work branch's head as the step found it.</param>
/// <param name="Manifest">The repository's manifest at <paramref name="StartRevision"/>.</param>
/// <param name="Reattached">Whether the sandbox is an earlier activity attempt's, which may hold a session.</param>
/// <param name="Interrupted">Whether the checkout starts from an earlier attempt's commits.</param>
internal sealed record StepCheckout(WorkingCopyRef Copy, string ParentBranch, string Baseline, string StartRevision, RepositoryManifest? Manifest,
    bool Reattached, bool Interrupted);

/// <summary>
/// The step's sandbox and the commits in it: creates the sandbox with its checkout and inputs, or attaches to it again;
/// pushes new commits to the hidden reference; and removes the sandbox when the attempt ends. A worker that dies leaves
/// the sandbox for the next one.
/// </summary>
/// <param name="step">The step.</param>
/// <param name="client">The sandbox client in the artifact store, copied into a new sandbox.</param>
internal sealed class StepWorkspace(AgentStep step, Func<CancellationToken, Task<ArtifactRef>> client)
{
    readonly StepCall call = step.Call;
    readonly AgentStepSpec spec = step.Spec;
    readonly AgentStepSettings settings = step.Settings;
    readonly string key = step.Key;
    readonly AgentPaths paths = step.Paths;
    readonly RepoRef repo = step.Repo;
    readonly string workBranch = step.WorkBranch;
    readonly ISandboxProvider sandboxes = step.Sandboxes;
    readonly IVcsProvider vcs = step.Vcs;
    readonly List<string> events = step.Events;
    readonly CancellationToken ct = step.Token;
    readonly string hiddenRef = WorkRefs.Hidden(step.Call.Step.WorkRunId ?? step.Call.Step.RunId, step.Call.Step.StepId);
    string startRevision = "";
    string baseline = "";
    string parentBranch = "";
    RepositoryManifest? manifest;
    string? hiddenRevision;
    string lastPushed = "";
    SandboxHandle? sandbox;
    WorkingCopyRef copy = null!;

    /// <summary>The step's sandbox; null until it is created or attached to.</summary>
    public SandboxHandle? Sandbox => sandbox;

    /// <summary>Creates or re-attaches to the sandbox.</summary>
    public async Task<StepCheckout> PrepareAsync()
    {
        var parent = parentBranch = spec.ParentBranches.GetValueOrDefault(repo.FullName) ?? await DefaultBranchAsync();
        var parentHead = Must(await vcs.ResolveAsync(repo, $"refs/heads/{parent}", ct), "read the parent branch")
                         ?? throw new StepCannotAnswerException($"{repo.FullName} has no branch {parent}");
        // The engine creates the run's work branch the first time a step touches the repository.
        var branch = Must(await vcs.EnsureBranchAsync(repo, workBranch, () => Task.FromResult(parentHead), ct), "create the work branch");
        if (branch.Created)
            events.Add($"created branch {workBranch} at {Revisions.Short(parentHead)}");

        // The run's change is what the work branch adds to its parent: from where they part, which is the parent's head
        // only until a sibling merges into it. The work branch's history always holds it, so the checkout does.
        baseline = Must(await vcs.MergeBaseAsync(repo, branch.Head, parentHead, ct), "find where the work branch parts from its parent")
                   ?? throw new StepCannotAnswerException($"{workBranch} shares no history with {parent} in {repo.FullName}");

        startRevision = branch.Head;
        // Where the step started, for a later clean_up route's reset.
        await step.EventAsync("start", $"{repo.FullName} {startRevision}", new() { Repository = repo.FullName, Revision = startRevision });
        manifest = await ManifestAsync();
        hiddenRevision = Must(await vcs.ResolveAsync(repo, hiddenRef, ct), "read the hidden reference");
        // An earlier attempt's commits are used only when they build on the branch as it is now. A hidden
        // reference behind the branch (the branch moved on, say by a catch-up) would rewind it.
        var useHidden = hiddenRevision is not null && hiddenRevision != startRevision
                        && Must(await vcs.DescendsFromAsync(repo, hiddenRevision, startRevision, ct), "compare the hidden reference with the work branch");
        if (hiddenRevision is not null && hiddenRevision != startRevision && !useHidden)
        {
            // The earlier attempt's commits are kept for a person under a reference of their own
            // before this attempt's pushes replace the hidden reference.
            var kept = WorkRefs.Superseded(call.Step.RunId, call.Step.StepId, hiddenRevision);
            if (Must(await vcs.ResolveAsync(repo, kept, ct), "read the superseded reference") is null)
                Must(await vcs.PushAsync(repo, kept, hiddenRevision, null, null, ct), "keep the superseded commits");
            events.Add($"hidden reference at {Revisions.Short(hiddenRevision)} does not build on {workBranch} at {Revisions.Short(startRevision)}: "
                + $"not used; kept as {kept}");
            await step.EventAsync("superseded", $"{hiddenRevision} as {kept}");
        }
        lastPushed = useHidden ? hiddenRevision! : startRevision;
        copy = new WorkingCopyRef(SandboxHandle.None, paths.Checkout);

        var attached = await sandboxes.AttachAsync(key, ct);
        if (attached.Ok && !(await step.EventsAsync()).Any(e => e.Kind == "sandbox"))
        {
            // A sandbox whose preparation did not finish is removed and made again.
            await sandboxes.DisposeAsync(attached.Value!, CancellationToken.None);
            attached = ProviderResult<SandboxHandle>.Failure("not_found", "the sandbox was not fully prepared");
        }

        if (attached.Ok)
        {
            sandbox = attached.Value!;
            copy = copy with { Sandbox = sandbox };
            events.Add("re-attached to the sandbox");
            await step.EventAsync("sandbox_attached", "re-attached " + sandbox.Id);
            return Checkout(reattached: true, interrupted: false);
        }

        if (attached.Error!.Reason != "not_found")
            Must(attached, "attach to the sandbox");
        // Not cancelled half way, which could leave a sandbox this attempt does not know of.
        sandbox = Must(await sandboxes.CreateAsync(new SandboxSpec(key, paths.Home, new Dictionary<string, string>(),
            [paths.Checkout, paths.Output, "/ff/inputs", "/ff/state", "/ff/tmp"], manifest?.Image), CancellationToken.None), "create the sandbox");
        copy = copy with { Sandbox = sandbox };
        // Root-owned and read-only. It runs as the agent's user, so its marker and log in /ff/state are hints the
        // agent could write: the engine decides "engine unreachable" from its own records.
        Must(await sandboxes.CopyInAsync(sandbox, await client(ct), paths.Client, readOnly: true, ct), "copy in the sandbox client");
        await AgentShellAsync("git config --global user.name 'Feature Flow agent' && git config --global user.email agent@feature-flow.invalid"
                              + " && git config --global safe.directory '*' && git config --global init.defaultBranch main", "configure git");

        var source = useHidden ? hiddenRevision! : startRevision;
        // The parent branch at its head too, as a local branch of its name: an agent has no remote, and a
        // conflict resolver merges it.
        if (parent != workBranch)
            Must(await vcs.CheckOutAsync(repo, $"refs/heads/{parent}", parentHead, parent, copy, ct), "check out the parent branch");
        Must(await vcs.CheckOutAsync(repo, useHidden ? hiddenRef : $"refs/heads/{workBranch}", source, workBranch, copy, ct), "check out the work branch");
        await step.ManifestCommandsAsync(sandbox, manifest?.Setup ?? [], "setup");
        await StageInputsAsync();
        if (settings.WriteAccess == "none")
            Must(await sandboxes.MakeReadOnlyAsync(sandbox, paths.Checkout, ct), "make the checkout read-only");
        events.Add($"sandbox created; checkout of {workBranch} at {Revisions.Short(source)}" + (useHidden ? " from the hidden reference" : ""));
        await step.EventAsync("sandbox", $"created {sandbox.Id}" + (sandboxes.NetworkAccess is { } access ? $" (network access: {access})" : ""));
        return Checkout(reattached: false, interrupted: useHidden);
    }

    StepCheckout Checkout(bool reattached, bool interrupted) => new(copy, parentBranch, baseline, startRevision, manifest, reattached, interrupted);

    /// <summary>
    /// The run's ticket (<c>run.tracker_issue</c>), read from the tracker now and staged read-only as
    /// <c>/ff/inputs/ticket.md</c>, so the agent reads its input without a tracker identity of its own. Null when the
    /// run has no tracker issue. An issue the tracker does not have stops the step for a person: its input cannot be trusted.
    /// </summary>
    async Task<object?> StageTicketAsync()
    {
        if (spec.TrackerIssue is not { } key)
            return null;
        if (step.Providers.ForRun("tracker", call.DryRun) is not ITrackerProvider tracker)
            throw new StepCannotAnswerException($"the run's tracker issue {key} cannot be read: no tracker provider is configured");
        var read = await tracker.GetIssueAsync(new IssueRef(key), ct);
        if (read is { Ok: false, Error.Reason: "not_found" })
            throw new StepCannotAnswerException($"the run's tracker issue {key} does not exist: {read.Error.Message}");
        var issue = Must(read, $"read the run's tracker issue {key}");
        var text = $"# {issue.Title}\n\n{issue.Body}\n\n---\n\nTracker issue {issue.Ref.Key}, status {issue.Status}"
            + (issue.Url is null ? "" : $", {issue.Url}") + "\n";
        const string path = "/ff/inputs/ticket.md";
        Must(await sandboxes.CopyInAsync(sandbox!,
                Must(await step.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)), path, readOnly: true, ct),
            "stage the ticket");
        return new { key = issue.Ref.Key, path };
    }

    /// <summary>
    /// The inputs manifest: inputs, consumed artifacts and skills staged read-only, the baseline, branches and output folder.
    /// </summary>
    async Task StageInputsAsync()
    {
        var staged = new List<object>();
        foreach (var (name, consumed) in settings.Consumed)
        {
            var path = $"/ff/inputs/artifacts/{name}";
            var reference = name == FindingsLedger.ViewName ? await LedgerViewAsync() : new ArtifactRef(consumed);
            Must(await sandboxes.CopyInAsync(sandbox!, reference, path, readOnly: true, ct), $"stage artifact {name}");
            staged.Add(new { name, path });
        }

        var skills = new List<object>();
        foreach (var (skill, files) in await SkillsAsync())
            foreach (var (file, text) in files)
            {
                var put = Must(await step.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct));
                var path = $"/ff/inputs/skills/{skill}/{file}";
                Must(await sandboxes.CopyInAsync(sandbox!, put, path, readOnly: true, ct), $"stage skill {skill}");
                if (file == "SKILL.md")
                    skills.Add(new { name = skill, path });
            }

        var ticket = await StageTicketAsync();
        var manifest = new
        {
            step = call.Step.StepId,
            repository = repo.FullName,
            checkout = paths.Checkout,
            work_branch = workBranch,
            parent_branch = parentBranch,
            baseline_commit = baseline,
            output_folder = paths.Output,
            inputs = call.Inputs.ToDictionary(kv => kv.Key, kv => JsonDocument.Parse(JsonOf(kv.Value)).RootElement),
            artifacts = staged,
            skills,
            ticket,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true });
        Must(await sandboxes.CopyInAsync(sandbox!, Must(await step.Store.PutAsync(new MemoryStream(bytes), ct)), paths.InputsManifest, readOnly: true, ct),
            "stage the inputs manifest");
    }

    /// <summary>An input value as JSON. Inputs reach the activity as YAML plain text, which is JSON for scalars, lists and maps.</summary>
    static string JsonOf(string plain)
    {
        try
        {
            using var _ = JsonDocument.Parse(plain);
            return plain;
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(plain);
        }
    }

    /// <summary>The step's skills, each a folder of files from the run's library lock.</summary>
    async Task<List<(string Name, List<(string File, string Text)> Files)>> SkillsAsync()
    {
        var list = new List<(string, List<(string, string)>)>();
        if (settings.Skills.Count == 0)
            return list;
        var lockDocument = await step.LockAsync();
        foreach (var reference in settings.Skills.Select(LibraryReference.TryParse).OfType<LibraryReference>())
        {
            var library = lockDocument.Libraries.FirstOrDefault(l => l.Name == reference.Library);
            if (library is null)
                continue;
            var prefix = $"skills/{reference.Name}/";
            var files = new List<(string, string)>();
            foreach (var (path, hash) in library.Files.Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal)))
                files.Add((path[prefix.Length..], await step.TextAsync(hash)));
            list.Add((reference.Name, files));
        }

        return list;
    }

    /// <summary>
    /// The run's ledger view as the step starts: every finding of this run and its children, with its ledger id
    /// and state, in the <c>findings_report</c> shape. Recorded as an event, so the timeline says what the agent was shown.
    /// </summary>
    async Task<ArtifactRef> LedgerViewAsync()
    {
        var ledger = Must(await step.Records.QueryAsync<FindingRecord>(Queries.Findings, new Dictionary<string, string> { ["run_id"] = call.Step.RunId }, ct));
        var view = Must(await step.Store.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(ArtifactShapes.WriteLibrary(FindingsLedger.View(ledger)))), ct),
            "store the ledger view");
        await step.EventAsync("findings_ledger", $"{ledger.Count} findings, {ledger.Count(f => f.State == FindingStates.Open)} open: {view.Id}");
        return view;
    }

    /// <summary>Pushes commits the working copy has beyond the last push to the hidden reference, as a bundle, with the expected old revision.</summary>
    public async Task PushCommitsAsync()
    {
        if (!step.Writes)
            return;
        var head = await vcs.GetRevisionAsync(copy, ct);
        if (!head.Ok || head.Value == lastPushed)
            return;
        var bundle = Must(await vcs.FetchCommitsAsync(copy, lastPushed, ct), "take the commits out of the sandbox");
        Must(await vcs.PushAsync(repo, hiddenRef, bundle.Head, bundle, hiddenRevision, ct), "push to the hidden reference");
        hiddenRevision = lastPushed = bundle.Head;
        events.Add($"pushed {Revisions.Short(bundle.Head)} to {hiddenRef}");
        await step.EventAsync("pushed", $"{bundle.Head} to {hiddenRef}");
    }

    /// <summary>The step reported and its work is published: keeps the sandbox client's log, and removes the sandbox.</summary>
    public async Task CloseAsync()
    {
        // The sandbox client's log of its calls to the engine, kept for diagnosis (reconnections, held hooks).
        if (await sandboxes.CopyOutAsync(sandbox!, "/ff/state/client.jsonl", ct) is { Ok: true } log)
            events.Add($"sandbox client log: {log.Value!.Id}");
        await sandboxes.DisposeAsync(sandbox!, CancellationToken.None);
    }

    /// <summary>The attempt failed: its commits stay on the hidden reference, when they can be pushed, and its sandbox goes.</summary>
    public async Task KeepCommitsAndDisposeAsync()
    {
        try
        {
            await PushCommitsAsync();
        }
        catch (Exception e) when (e is ApplicationFailureException or StepWorkException or StepCannotAnswerException)
        {
        }

        await sandboxes.DisposeAsync(sandbox!, CancellationToken.None);
    }

    /// <summary>The step was cancelled: stops its agent, keeps its commits on the hidden reference, and removes the sandbox.</summary>
    public async Task CancelAsync(Func<SandboxHandle, Task> stopAgent)
    {
        // The step is cancelled already, so nothing here uses its token; and whatever fails, the sandbox is removed.
        if (sandbox is null)
        {
            // Cancelled before it had a sandbox: an earlier attempt, whose worker died, may have left one.
            if (await sandboxes.AttachAsync(key, CancellationToken.None) is { Ok: true } left)
            {
                sandbox = left.Value!;
                await RemoveCancelledAsync();
            }

            return;
        }

        try
        {
            await stopAgent(sandbox);
            var head = await vcs.GetRevisionAsync(copy, CancellationToken.None);
            if (step.Writes && head.Ok && head.Value != lastPushed)
            {
                var bundle = await vcs.FetchCommitsAsync(copy, lastPushed, CancellationToken.None);
                if (bundle.Ok)
                    await vcs.PushAsync(repo, hiddenRef, bundle.Value!.Head, bundle.Value, hiddenRevision, CancellationToken.None);
            }
        }
        finally
        {
            await RemoveCancelledAsync();
        }
    }

    async Task RemoveCancelledAsync()
    {
        var removed = await sandboxes.DisposeAsync(sandbox!, CancellationToken.None);
        if (!removed.Ok)
            step.Context.Logger.LogWarning("Could not remove the sandbox {Sandbox} of the cancelled step {Step}: {Reason}: {Message}",
                sandbox!.Id, key, removed.Error!.Reason, removed.Error.Message);
        await step.EventAsync("cancelled",
            removed.Ok ? "the step was cancelled; its sandbox was removed" : "the step was cancelled; its sandbox could not be removed");
    }

    /// <summary>
    /// The parent branch of a run that is not a child: the repository's default branch, read from the code host. An
    /// installation with no code host provider takes <c>main</c>.
    /// </summary>
    async Task<string> DefaultBranchAsync()
    {
        if (step.Providers.ForRun("code_host", call.DryRun) is not ICodeHostProvider host)
        {
            events.Add("no code host is configured: the parent branch is taken to be main");
            return "main";
        }

        return Must(await host.GetDefaultBranchAsync(repo, ct), "read the default branch");
    }

    /// <summary>The repository manifest at the work branch as the step found it, read through the code host and recorded by hash.</summary>
    async Task<RepositoryManifest?> ManifestAsync()
    {
        if (step.Providers.ForRun("code_host", call.DryRun) is not ICodeHostProvider host)
            return null;
        if (Must(await host.ReadManifestAsync(repo, startRevision, ct), "read the repository manifest") is not { } read)
            return null;
        await step.EventAsync("manifest", $"{repo.FullName} {read.Hash} at {startRevision}");
        return read;
    }

    async Task AgentShellAsync(string script, string what)
    {
        var run = Must(await sandboxes.RunAsync(sandbox!, new SandboxCommand(["sh", "-c", script]), $"{key}/{Guid.NewGuid():N}", ct), what);
        if (run.Exit != 0)
            throw new ApplicationFailureException($"could not {what} in the sandbox: {run.Output.Trim()}", errorType: "infrastructure");
    }
}
