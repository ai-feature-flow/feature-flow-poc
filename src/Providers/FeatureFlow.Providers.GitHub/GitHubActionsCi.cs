using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.GitHub;

/// <summary>
/// The GitHub Actions CI provider (docs/06 section 3.5). A run is dispatched on the repository's default branch with
/// the revision as the workflow's <c>commit_sha</c> input, so the workflow definition, and what it does with the
/// repository's secrets, always comes from the reviewed default branch, never from a file the agent could edit.
/// The dispatch returns the run's id (<c>return_run_details</c>), which the engine records (LOG 147); a trigger retried
/// after a lost answer dispatches again, and the rare duplicate run is accepted. Runs are polled, never awaited.
/// </summary>
public sealed class GitHubActionsCi(GitHubApi api, Func<IArtifactStoreProvider> store) : ICiProvider
{
    static readonly IReadOnlyDictionary<string, string> Permissions = GitHubApi.CiPermissions;
    static readonly IReadOnlyDictionary<string, string> ReadPermissions = new Dictionary<string, string> { ["contents"] = "read", ["actions"] = "read" };

    /// <summary>
    /// The one cap on downloads: an artifact that says it is larger is skipped, and an artifact or log download, or a
    /// result file decompressed from an artifact, that runs past it is refused. Result files are small, and the workflow
    /// is the repository's to change.
    /// </summary>
    public long MaxDownloadBytes { get; init; } = 100L * 1024 * 1024;

    /// <summary>
    /// How long after its dispatch a run GitHub answers 404 for is still reported queued (LOG 500): GitHub's run lookup
    /// can miss a run for a few seconds after the dispatch returned its id. After this, 404 is <c>not_found</c>.
    /// </summary>
    public TimeSpan DispatchGrace { get; init; } = TimeSpan.FromMinutes(5);

    public ProviderDescription Describe() => new("ci", "github_actions", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => api.CheckAsync(cancellationToken);

    Task<GitHubResponse> Send(RepoRef repo, HttpMethod method, string path, object? body, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? permissions = null) =>
        api.SendAsync(repo, permissions ?? (method == HttpMethod.Get ? ReadPermissions : Permissions), method, $"/repos/{repo.FullName}{path}", body, cancellationToken);

    /// <summary>
    /// The workflow must declare a <c>commit_sha</c> input: it runs from the default branch and must check out the
    /// revision. The provider sets <c>commit_sha</c>; the job's other inputs pass as they are.
    /// </summary>
    public Task<ProviderResult<CiRunRef>> TriggerAsync(RepoRef repo, CiJobRef job, string revision, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (!GitHubApi.IsRevision(revision))
                throw ProviderCall.Failure("validation_failed", $"{revision} is not a commit SHA");
            var repository = await Send(repo, HttpMethod.Get, "", null, cancellationToken, ReadPermissions);
            if (repository.Code != 200 || repository.Json?["default_branch"]?.GetValue<string>() is not { } defaultBranch)
                throw repository.Unexpected("GET the repository");
            var declared = await DeclaredInputsAsync(repo, job.Workflow, defaultBranch, cancellationToken);
            if (!declared.Contains("commit_sha"))
                throw ProviderCall.Failure("validation_failed",
                    $"{job.Workflow} on {defaultBranch} declares no commit_sha input, so it cannot build {revision}: workflows run from the default branch");
            var inputs = new Dictionary<string, string>(job.Inputs) { ["commit_sha"] = revision };

            var dispatched = await Send(repo, HttpMethod.Post, $"/actions/workflows/{GitHubApi.Escape(job.Workflow)}/dispatches",
                new Dictionary<string, object> { ["ref"] = defaultBranch, ["inputs"] = inputs, ["return_run_details"] = true }, cancellationToken);
            // 200 with the run (return_run_details); the only documented success.
            if (dispatched.Code != 200 || dispatched.Json?["workflow_run_id"]?.GetValue<long>() is not { } id)
                throw dispatched.Unexpected("POST the dispatch");
            return new CiRunRef(repo, id.ToString(System.Globalization.CultureInfo.InvariantCulture), revision,
                dispatched.Json["html_url"]?.GetValue<string>(), DateTimeOffset.UtcNow);
        });

    async Task<IReadOnlySet<string>> DeclaredInputsAsync(RepoRef repo, string workflow, string reference, CancellationToken cancellationToken)
    {
        var text = await GitHubCodeHost.ReadAtAsync(api, repo, ReadPermissions, ".github/workflows/" + workflow, reference, cancellationToken);
        if (text is null)
            throw ProviderCall.Failure("validation_failed", $"{workflow} does not exist on {reference}");
        return DispatchInputs(Encoding.UTF8.GetString(text));
    }

    static bool IsRunId(string id) => id.Length > 0 && id.All(char.IsAsciiDigit);

    async Task<JsonNode> RunAsync(CiRunRef run, CancellationToken cancellationToken)
    {
        if (!IsRunId(run.Id))
            throw ProviderCall.Failure("not_found", $"{run.Id} is not a run id");
        var response = await Send(run.Repo, HttpMethod.Get, $"/actions/runs/{GitHubApi.Escape(run.Id)}", null, cancellationToken, ReadPermissions);
        return response.Code == 200 ? response.Json! : throw response.Unexpected("GET the run");
    }

    /// <summary>
    /// GitHub's run states: <c>queued</c>, <c>waiting</c>, <c>requested</c> and <c>pending</c> are queued. A run that
    /// answers 404 within <see cref="DispatchGrace"/> of its dispatch is queued too: GitHub has not caught up with it yet.
    /// </summary>
    public Task<ProviderResult<CiRunStatus>> GetRunStatusAsync(CiRunRef run, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            try
            {
                return Status(await RunAsync(run, cancellationToken));
            }
            catch (ProviderException e) when (e.Error.Reason == "not_found" && IsRunId(run.Id) && run.DispatchedAt is { } at && DateTimeOffset.UtcNow - at < DispatchGrace)
            {
                return new CiRunStatus(CheckStates.Queued, null);
            }
        });

    static CiRunStatus Status(JsonNode run) => run["status"]?.GetValue<string>() switch
    {
        "completed" => new CiRunStatus(CheckStates.Completed, GitHubCodeHost.Conclusion(run["conclusion"]?.GetValue<string>())),
        "in_progress" => new CiRunStatus(CheckStates.InProgress, null),
        _ => new CiRunStatus(CheckStates.Queued, null),
    };

    /// <summary>
    /// The run's jobs, and its artifacts unpacked: each <c>.trx</c>, <c>.sarif</c> and JUnit XML file is copied into the
    /// artifact store unparsed. Expired artifacts are skipped.
    /// </summary>
    public Task<ProviderResult<CiRunResult>> ReadResultsAsync(CiRunRef run, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var status = Status(await RunAsync(run, cancellationToken));
            if (status.State != CheckStates.Completed)
                throw ProviderCall.Failure("validation_failed", $"run {run.Id} has not completed");

            var jobs = await api.ListAsync(run.Repo, ReadPermissions, $"/repos/{run.Repo.FullName}/actions/runs/{run.Id}/jobs", j => j["jobs"] as JsonArray, cancellationToken);
            var artifacts = await api.ListAsync(run.Repo, ReadPermissions, $"/repos/{run.Repo.FullName}/actions/runs/{run.Id}/artifacts", j => j["artifacts"] as JsonArray,
                cancellationToken);

            var files = new List<CiResultFile>();
            foreach (var artifact in artifacts.Where(a => a["expired"]?.GetValue<bool>() != true && (a["size_in_bytes"]?.GetValue<long>() ?? 0) <= MaxDownloadBytes))
            {
                await using var zip = await DownloadAsync(run.Repo, $"/actions/artifacts/{artifact["id"]!.GetValue<long>()}/zip", MaxDownloadBytes, cancellationToken);
                ZipArchive archive;
                try
                {
                    archive = new ZipArchive(zip, ZipArchiveMode.Read);
                }
                catch (InvalidDataException)
                {
                    throw ProviderCall.Failure("validation_failed", $"artifact {artifact["name"]} is not a zip");
                }

                using var _ = archive;
                // Only entries named like result files are read, each under the same cap as it decompresses (its stated size can lie).
                foreach (var entry in archive.Entries.Where(e => e.Length > 0 && MayBeResult(e.FullName)))
                {
                    using var reader = new MemoryStream();
                    await using (var source = entry.Open())
                        if (!await GitHubApi.CopyCappedAsync(source, reader, MaxDownloadBytes, cancellationToken))
                            throw ProviderCall.Failure("validation_failed", $"{entry.FullName} in artifact {artifact["name"]} is larger than {MaxDownloadBytes} bytes");
                    if (FormatOf(entry.FullName, reader.ToArray()) is not { } format)
                        continue;
                    reader.Position = 0;
                    var stored = (await store().PutAsync(reader, cancellationToken)).Unwrap();
                    files.Add(new CiResultFile($"{artifact["name"]?.GetValue<string>()}/{entry.FullName}", format, stored));
                }
            }

            return new CiRunResult(status.Conclusion!,
                jobs.Select(j => new CiJobResult(j["name"]!.GetValue<string>(), GitHubCodeHost.Conclusion(j["conclusion"]?.GetValue<string>()),
                    j["html_url"]?.GetValue<string>())).ToList(), files);
        });

    static bool MayBeResult(string name) =>
        name.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".sarif.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>A result file's format, from its name and, for XML, its root element; null for anything else.</summary>
    public static string? FormatOf(string name, byte[] content)
    {
        if (name.EndsWith(".trx", StringComparison.OrdinalIgnoreCase))
            return ResultFormats.Trx;
        if (name.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sarif.json", StringComparison.OrdinalIgnoreCase))
            return ResultFormats.Sarif;
        if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return null;
        var head = Encoding.UTF8.GetString(content, 0, Math.Min(content.Length, 2048));
        return head.Contains("<testsuites", StringComparison.Ordinal) || head.Contains("<testsuite", StringComparison.Ordinal) ? ResultFormats.Junit : null;
    }

    /// <summary>
    /// The log of the job a check links to (<c>.../actions/runs/&lt;run&gt;/job/&lt;job&gt;</c>): GitHub answers 302 to a
    /// short-lived download of its text, which is copied into the artifact store. A check that links to no job of the
    /// repository is another app's.
    /// </summary>
    public Task<ProviderResult<ArtifactRef>> ReadLogAsync(RepoRef repo, CheckRun check, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (JobId(repo, check.Url) is not { } job)
                throw ProviderCall.Failure("not_found", $"{check.Name} is not a GitHub Actions job of {repo.FullName}");
            await using var log = await DownloadAsync(repo, $"/actions/jobs/{job}/logs", MaxDownloadBytes, cancellationToken);
            return (await store().PutAsync(log, cancellationToken)).Unwrap();
        });

    /// <summary>The job id in a check's link, when it is a job of <paramref name="repo"/>.</summary>
    static string? JobId(RepoRef repo, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link))
            return null;
        var parts = link.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is [var owner, var name, "actions", "runs", _, "job", var job] && IsRunId(job)
               && string.Equals($"{owner}/{name}", repo.FullName, StringComparison.OrdinalIgnoreCase)
            ? job
            : null;
    }

    async Task<Stream> DownloadAsync(RepoRef repo, string path, long maxBytes, CancellationToken cancellationToken)
    {
        var response = await Send(repo, HttpMethod.Get, path, null, cancellationToken, ReadPermissions);
        return response.Code == 302 && response.Location is { } location
            ? await api.DownloadAsync(location, maxBytes, cancellationToken)
            : throw response.Unexpected($"GET {path}");
    }

    /// <summary>CI is configured when the revision has a workflow file (<c>.yml</c> or <c>.yaml</c>) in <c>.github/workflows</c>.</summary>
    public Task<ProviderResult<bool>> HasCiAsync(RepoRef repo, string revision, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            if (!GitHubApi.IsRevision(revision))
                throw ProviderCall.Failure("validation_failed", $"{revision} is not a commit SHA");
            GitHubResponse listing;
            try
            {
                listing = await Send(repo, HttpMethod.Get, $"/contents/.github/workflows?ref={GitHubApi.Escape(revision)}", null, cancellationToken, ReadPermissions);
            }
            catch (ProviderException e) when (e.Error.Reason == "not_found")
            {
                return false;
            }

            listing.Expect(200, "GET the workflow folder");
            return (listing.Json as JsonArray ?? []).Any(f => f?["type"]?.GetValue<string>() == "file"
                && f["name"]?.GetValue<string>() is { } n && (n.EndsWith(".yml", StringComparison.Ordinal) || n.EndsWith(".yaml", StringComparison.Ordinal)));
        });

    /// <summary>The inputs a workflow's <c>workflow_dispatch</c> trigger declares; empty when it declares none or does not parse.</summary>
    public static IReadOnlySet<string> DispatchInputs(string text)
    {
        var diagnostics = new DiagnosticBag();
        if (YamlText.Parse(text, "workflow", diagnostics) is not YMap root || diagnostics.HasErrors)
            return new HashSet<string>();
        var inputs = (root["on"] as YMap)?["workflow_dispatch"] is YMap dispatch ? dispatch["inputs"] as YMap : null;
        return inputs?.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
    }
}
