using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Engine.Actions;

/// <summary>An <c>artifact.import</c>'s provenance: the repository and exact commit, and each file with the artifact it became.</summary>
public sealed record ImportRecord(string Repository, string Commit, string Folder, IReadOnlyList<ImportedFile> Files);

/// <summary>One imported file: its path in the repository, the artifact's name and declared type, its reference, and the content's hash.</summary>
public sealed record ImportedFile(string Path, string Name, string? Type, string Ref, string Hash);

/// <summary>
/// An <c>artifact.publish</c>'s record, on <c>published</c> and on <c>conflict</c>: where it wrote (the repository, the base
/// branch the pull request targets, the publication branch), the commit and pull request (null on a conflict, or when the
/// files already matched the base), and each file. <see cref="Conflict"/> says why the branch could not be updated.
/// </summary>
public sealed record Publication(string Repository, string Base, string Branch, string? Commit, string? PullRequest, IReadOnlyList<PublishedFile> Files,
    string? Conflict = null);

/// <summary>One published file: its path in the repository, and the artifact it came from at its exact reference.</summary>
public sealed record PublishedFile(string Path, string Artifact, string Ref);

/// <summary>
/// The artifact actions: <c>artifact.import</c> (from a repository at an exact commit) and <c>artifact.publish</c>, whose
/// files are named artifacts of this run.
/// </summary>
static class Artifacts
{
    const int MaxFiles = 64;
    const int MaxFileBytes = 1024 * 1024;

    /// <summary>
    /// <c>artifact.import</c>: reads <c>files</c> (each <c>{ path, name, type }</c>, relative to <c>folder</c>) from
    /// <c>repository</c> at <c>commit</c>, a full commit id, so the content is pinned; registers each as the artifact it names,
    /// which the step must declare for <c>imported</c>. A YAML or JSON file must parse. Every other artifact the step declares
    /// for <c>imported</c> receives the <see cref="ImportRecord"/>. Importing is not approval.
    /// </summary>
    public static async Task<ActionResult> ImportAsync(ActionRun run)
    {
        var repo = run.Repository();
        var commit = run.String("commit") ?? throw ActionStop.CannotAnswer("artifact.import needs commit: a full commit id");
        if (!IsCommit(commit))
            throw ActionStop.CannotAnswer(
                $"artifact.import's commit must be a full commit id (40 or 64 hexadecimal characters), not '{commit}': a branch or tag can move");
        var folder = SafePath(run.String("folder") ?? "", "folder", allowEmpty: true);
        var files = Maps(run, "files");
        if (files.Count is 0 or > MaxFiles)
            throw ActionStop.CannotAnswer($"artifact.import takes 1 to {MaxFiles} files, not {files.Count}");
        var declared = run.Call.Contract.ArtifactsFor("imported").ToList();
        var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
        var imported = new List<ImportedFile>();
        var errors = new List<string>();
        foreach (var file in files)
        {
            var path = Join(folder, SafePath(Text(file, "path"), "a file's path"));
            var name = Text(file, "name");
            if (!declared.Contains(name))
                throw ActionStop.CannotAnswer($"artifact.import: '{name}' is not an artifact the step declares for imported");
            if (artifacts.ContainsKey(name))
                throw ActionStop.CannotAnswer($"artifact.import names '{name}' twice");
            var read = ActionRun.Must(await run.CodeHost.ReadFileAsync(repo, path, commit, run.Ct), $"read {path} at {Revisions.Short(commit)}")
                       ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no file {path} at {commit}");
            if (Encoding.UTF8.GetByteCount(read.Content) > MaxFileBytes)
                throw ActionStop.CannotAnswer($"{path} is larger than {MaxFileBytes} bytes");
            if (ParseError(path, read.Content) is { } error)
                throw ActionStop.CannotAnswer($"{path} at {Revisions.Short(commit)} does not parse: {error}");
            var reference = await PutTextAsync(run, read.Content);
            artifacts[name] = reference;
            imported.Add(new ImportedFile(path, name, Value(file, "type") as string, reference, Hash(read.Content)));
            errors.AddRange(await CheckTypeAsync(run, name, Value(file, "type") as string, path, read.Content, reference));
        }

        if (errors.Count > 0)
            throw ActionStop.CannotAnswer($"the files at {Revisions.Short(commit)} do not fit their types:\n{string.Join("\n", errors)}");

        var record = await run.PutJsonAsync(new ImportRecord(repo.FullName, commit, folder, imported));
        foreach (var name in declared.Where(n => !artifacts.ContainsKey(n)))
            artifacts[name] = record;
        run.Events.Add($"imported {string.Join(", ", imported.Select(f => $"{f.Path} as {f.Name}"))} from {repo.FullName} at {Revisions.Short(commit)}");
        var values = new Dictionary<string, string>(run.Call.Contract.ZeroOutputs, StringComparer.Ordinal);
        return ActionResult.Reported(new StepReport("imported", values, artifacts, $"{run.Call.Step.StepId}: imported"), run.Events);
    }

    /// <summary>
    /// A typed file checked against the run's version of its type, as an agent's report is: its errors. Unchecked
    /// without a type, or without a lock (<see cref="ActionScope.None"/>).
    /// </summary>
    static async Task<IReadOnlyList<string>> CheckTypeAsync(ActionRun run, string name, string? declared, string path, string text, string reference)
    {
        if (declared is null || run.Scope.LockRef is not { } lockRef)
            return [];
        var lockDocument = JsonSerializer.Deserialize<Library.LibraryLock>(await run.ReadTextAsync(lockRef), ActionRun.JsonOptions)!;
        var type = await lockDocument.ArtifactTypeAsync(declared, run.ReadTextAsync)
                   ?? throw ActionStop.CannotAnswer($"{path}'s type {declared} is not in the run's libraries, so it cannot be checked");
        // A type set by an expression is known only now; a literal one was refused at load.
        if (type.Evidence)
            throw ActionStop.CannotAnswer(
                $"artifact.import may not import {path} as evidence type {declared}; an imported file is not evidence the engine made");
        try
        {
            // The ledger is for a type's validators, which may check that a finding exists in it; a type with none is not given it.
            IReadOnlyList<FindingRecord> findings = type.Validators.Count == 0
                ? []
                : ActionRun.Must(await run.Provider<IRecordStoreProvider>("record_store").QueryAsync<FindingRecord>(Queries.Findings,
                    new Dictionary<string, string> { ["run_id"] = run.Call.Step.RunId }, run.Ct), "read the findings ledger");
            return await ArtifactTypeCheck.CheckAsync(type, name, declared, path, text, reference, run.Providers, run.Scope.Repositories, findings, run.Ct);
        }
        catch (ArtifactCheckException e) when (e.Infrastructure)
        {
            throw new ActionInfrastructureException(e.Message);
        }
        catch (ArtifactCheckException e)
        {
            throw ActionStop.CannotAnswer(e.Message);
        }
    }

    /// <summary>
    /// <c>artifact.publish</c>: commits named artifacts to <c>repository</c> under <c>folder</c> (<c>files</c>, each
    /// <c>{ artifact, path }</c>) on the step's own branch, and opens a pull request into the default branch; a person merges
    /// it. Run again, the step replaces its branch with a new commit on the default branch as it is now, and updates the pull
    /// request if it is still open, else opens another. A branch that holds a commit the step did not make, or that moves
    /// while it writes, is <c>conflict</c>, so nobody's work is overwritten.
    /// </summary>
    public static async Task<ActionResult> PublishAsync(ActionRun run)
    {
        var repo = run.Repository();
        var folder = SafePath(run.String("folder") ?? "", "folder", allowEmpty: true);
        var files = Maps(run, "files");
        if (files.Count is 0 or > MaxFiles)
            throw ActionStop.CannotAnswer($"artifact.publish takes 1 to {MaxFiles} files, not {files.Count}");
        var sources = new List<(string Path, string Artifact, string Ref)>();
        foreach (var file in files)
        {
            var name = Text(file, "artifact");
            var entry = run.Scope.Latest(name) ?? throw ActionStop.CannotAnswer($"artifact.publish: no step of this run has produced '{name}'");
            var path = Join(folder, SafePath(Text(file, "path"), "a file's path"));
            if (sources.Any(s => s.Path == path))
                throw ActionStop.CannotAnswer($"artifact.publish writes {path} twice");
            sources.Add((path, name, entry.Ref));
        }

        var baseBranch = ActionRun.Must(await run.CodeHost.GetDefaultBranchAsync(repo, run.Ct), "read the default branch");
        var baseHead = ActionRun.Must(await run.Vcs.ResolveAsync(repo, "refs/heads/" + baseBranch, run.Ct), $"read {baseBranch}")
                       ?? throw ActionStop.CannotAnswer($"{repo.FullName} has no branch {baseBranch}");

        var branch = $"ff/publish/{WorkRefs.Safe(run.WorkRunId)}/{WorkRefs.Safe(run.Call.Step.StepId)}";
        var branchHead = ActionRun.Must(await run.Vcs.ResolveAsync(repo, "refs/heads/" + branch, run.Ct), $"read {branch}");
        var published = sources.Select(s => new PublishedFile(s.Path, s.Artifact, s.Ref)).ToList();
        async Task<ActionResult> ConflictAsync(string why)
        {
            run.Events.Add("conflict: " + why);
            return run.Report("conflict", evidence: await run.PutJsonAsync(new Publication(repo.FullName, baseBranch, branch, null, null, published, why)));
        }

        // This execution's commit: already pushed when the step is a retry.
        var commit = (await run.EventsAsync()).LastOrDefault(e => e.Kind == CommitEvent)?.Data?.Revision;
        if (branchHead is null || branchHead != commit)
        {
            if (branchHead is not null && !await run.RecordedAsync(CommitEvent, branchHead))
                return await ConflictAsync($"{branch} is at {Revisions.Short(branchHead)}, a commit this step did not make; "
                    + "keep that work elsewhere, delete the branch, and run the step again");
            await using var session = await SandboxSession.OpenAsync(run, repo, "refs/heads/" + baseBranch, baseHead, branch, null, "publish");
            foreach (var source in sources)
                await session.CopyInAsync(source.Ref, source.Path);
            commit = ActionRun.Must(await run.Vcs.CommitAllAsync(session.Copy,
                $"Publish {string.Join(", ", sources.Select(s => s.Path))}\n\n" +
                $"Published by Feature Flow for run {run.Call.Step.RunId}, step {run.Call.Step.StepId}.", run.Ct),
                "commit the publication");
            if (commit is null)
            {
                run.Events.Add($"{string.Join(", ", sources.Select(s => s.Path))} already hold this content on {baseBranch}: nothing to publish" +
                               (branchHead is null ? "" : $"; {branch}, and its pull request if one is open, are left as they were"));
                return run.Report("published", new Dictionary<string, object?> { ["pull_request"] = "", ["commit"] = "" },
                    await run.PutJsonAsync(new Publication(repo.FullName, baseBranch, branch, null, null, published)),
                    $"{baseBranch} already holds these files");
            }

            var bundle = ActionRun.Must(await run.Vcs.FetchCommitsAsync(session.Copy, baseHead, run.Ct), "take the publication's commit");
            await run.EventAsync(CommitEvent, commit, new() { Revision = commit });
            var pushed = await run.Vcs.PushAsync(repo, "refs/heads/" + branch, commit, bundle, branchHead, run.Ct);
            if (pushed is { Ok: false, Error.Reason: "base_moved" })
                return await ConflictAsync($"{branch} moved while the publication was written");
            ActionRun.Must(pushed, "push the publication");
        }

        var spec = new PullRequestSpec(run.String("title") ?? $"Publish {string.Join(", ", sources.Select(s => s.Artifact))} from {run.Call.Step.RunId}",
            run.String("body") ?? $"Published by Feature Flow: {string.Join(", ", sources.Select(s => $"`{s.Path}` from {s.Artifact}"))}.", branch, baseBranch);
        // Keyed by run and branch: the step's open pull request is updated; a closed or merged one is not found, so another opens.
        var pr = ActionRun.Format(ActionRun.Must(
            await run.CodeHost.OpenPullRequestAsync(repo, spec, $"{run.WorkRunId}/{branch}", run.Ct), "open the pull request"));
        run.Events.Add($"published {sources.Count} file(s) to {repo.FullName} {branch} at {Revisions.Short(commit)}, pull request {pr}");
        return run.Report("published", new Dictionary<string, object?> { ["pull_request"] = pr, ["commit"] = commit },
            await run.PutJsonAsync(new Publication(repo.FullName, baseBranch, branch, commit, pr, published)));
    }

    /// <summary>The event recording a commit the step made: a retry adopts it, and a later execution may replace it.</summary>
    const string CommitEvent = "publish_commit";

    static async Task<string> PutTextAsync(ActionRun run, string text) =>
        ActionRun.Must(await run.Provider<IArtifactStoreProvider>("artifact_store")
            .PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), run.Ct), "store the artifact").Id;

    static string Hash(string text) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    static bool IsCommit(string text) => text.Length is 40 or 64 && text.All(Uri.IsHexDigit);

    /// <summary>A relative path inside the repository: no leading slash, no <c>..</c> or empty parts, nothing under <c>.git</c>.</summary>
    static string SafePath(string path, string what, bool allowEmpty = false)
    {
        var trimmed = path.Trim().TrimEnd('/');
        if (trimmed.Length == 0 && allowEmpty)
            return "";
        var parts = trimmed.Split('/');
        if (trimmed.Length == 0 || trimmed.StartsWith('/') || trimmed.Contains('\\', StringComparison.Ordinal)
            || parts.Any(p => p.Length == 0 || p is "." or ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw ActionStop.CannotAnswer($"{what} '{path}' must be a relative path inside the repository");
        return trimmed;
    }

    static string Join(string folder, string path) => folder.Length == 0 ? path : $"{folder}/{path}";

    static List<IDictionary<string, object?>> Maps(ActionRun run, string name)
    {
        var list = new List<IDictionary<string, object?>>();
        foreach (var item in run.Inputs.GetValueOrDefault(name) as IEnumerable<object?> ?? [])
            list.Add(item as IDictionary<string, object?> ?? throw ActionStop.CannotAnswer($"each of {run.Call.What}'s {name} is a map, not {item}"));
        return list;
    }

    static object? Value(IDictionary<string, object?> map, string key) => map.TryGetValue(key, out var value) ? value : null;

    static string Text(IDictionary<string, object?> map, string key) =>
        Value(map, key) as string is { Length: > 0 } text ? text : throw ActionStop.CannotAnswer($"each file needs {key}");

    /// <summary>Why a YAML or JSON file does not parse, or null; other files are taken as they are.</summary>
    static string? ParseError(string path, string content)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".yaml" or ".yml" or ".json"))
            return null;
        var d = new DiagnosticBag();
        YamlText.Parse(content, path, d);
        return d.HasErrors ? string.Join("; ", d.Select(x => x.Message)) : null;
    }
}
