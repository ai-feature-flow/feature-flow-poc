using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.Git;

/// <summary>
/// The Git VCS provider. The remote is reached from a cache of bare clones on the worker, in a folder of this process's
/// own under the cache root, with a credential from the broker given to <c>git</c> in its environment, never in a
/// command line or a URL. A working copy in a sandbox is reached through the sandbox provider; commits leave it as a
/// bundle. Every push names the revision it expects the reference to have, so the remote refuses it if anything moved
/// (<c>base_moved</c>).
/// </summary>
public sealed class GitVcs(
    string remoteTemplate,
    string cache,
    Func<ISandboxProvider> sandboxes,
    Func<IArtifactStoreProvider> store,
    Func<ICredentialBroker?> broker) : IVcsProvider
{
    readonly ConcurrentDictionary<string, Credential> credentials = new();
    static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>
    /// This process's folder under the cache root: its id and a random suffix (process ids repeat across containers and
    /// restarts), so no other process uses its clones and only the in-process gate per clone is needed.
    /// </summary>
    static readonly string ProcessFolder = $"p{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>Where this process keeps its clones.</summary>
    public string CacheFolder { get; } = Path.Combine(cache, ProcessFolder);

    public ProviderDescription Describe() => new("vcs", "git", "0.1.0");

    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            EnsureCache();
            if (await TryGitAsync(CacheFolder, ["--version"], null, cancellationToken) is null)
                throw ProviderCall.Failure("unreachable", "git cannot be run on the worker");
        });

    /// <summary>Creates the cache folder; a disk the worker cannot write is infrastructure, not an exception.</summary>
    void EnsureCache()
    {
        try
        {
            Directory.CreateDirectory(CacheFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ProviderCall.Failure("internal_error", $"the clone cache {CacheFolder} cannot be created: {e.Message}");
        }
    }

    string UrlOf(RepoRef repo) => remoteTemplate.Replace("{repo}", repo.FullName, StringComparison.Ordinal);

    string CacheOf(RepoRef repo) => Path.Combine(CacheFolder, repo.FullName.Replace('/', '_') + ".git");

    public Task<ProviderResult<string?>> ResolveAsync(RepoRef repo, string reference, CancellationToken cancellationToken) =>
        RunWithCredentialAsync(fresh => ResolveOnceAsync(repo, reference, fresh, cancellationToken), cancellationToken);

    async Task<string?> ResolveOnceAsync(RepoRef repo, string reference, bool fresh, CancellationToken cancellationToken)
    {
        OperationTimeout.Value = CommandTimeout;
        var env = await EnvironmentAsync(repo, write: false, fresh, cancellationToken);
        EnsureCache();
        var run = await GitAsync(CacheFolder, ["ls-remote", UrlOf(repo), reference], env, "read the remote", cancellationToken);
        var line = run.Output.Split('\n').FirstOrDefault(l => l.EndsWith("\t" + reference, StringComparison.Ordinal));
        return line?.Split('\t')[0];
    }

    public Task<ProviderResult<Unit>> CheckOutAsync(RepoRef repo, string sourceReference, string revision, string branch, WorkingCopyRef target,
        CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var bundled = "";
            var bundle = (await WithCacheAsync(repo, async (dir, env, op) =>
            {
                bundled = $"{op}/bundle";
                await GitAsync(dir, ["fetch", "--no-tags", UrlOf(repo), $"+{sourceReference}:{op}/checkout"], env, "fetch", cancellationToken);
                var file = Path.Combine(dir, $"checkout-{Guid.NewGuid():N}.bundle");
                try
                {
                    await GitAsync(dir, ["update-ref", $"{op}/bundle", revision], env, "mark the revision", cancellationToken);
                    await GitAsync(dir, ["bundle", "create", file, $"{op}/bundle"], env, "bundle the checkout", cancellationToken);
                    await using var stream = File.OpenRead(file);
                    return (await store().PutAsync(stream, cancellationToken)).Unwrap();
                }
                finally
                {
                    File.Delete(file);
                }
            }, write: false, cancellationToken)).Unwrap();

            var inSandbox = "/ff/tmp/checkout.bundle";
            (await sandboxes().CopyInAsync(target.Sandbox, bundle, inSandbox, readOnly: false, cancellationToken)).Unwrap();
            var path = target.Path;
            // A repository with no remote: the agent has nothing to push to.
            var script = $"set -e; git init -q {Q(path)}; cd {Q(path)}; git fetch -q {Q(inSandbox)} {Q(bundled)}; " +
                         $"git checkout -q -B {Q(branch)} {Q(revision)}; rm -f {Q(inSandbox)}";
            await ShAsync(target.Sandbox, new SandboxCommand(["sh", "-c", script]), $"checkout/{Guid.NewGuid():N}", cancellationToken);
        });

    public Task<ProviderResult<string>> GetRevisionAsync(WorkingCopyRef copy, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () => (await InCopyAsync(copy, "git rev-parse HEAD", cancellationToken)).Trim());

    public Task<ProviderResult<bool>> IsDirtyAsync(WorkingCopyRef copy, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () => (await InCopyAsync(copy, "git status --porcelain", cancellationToken)).Trim().Length > 0);

    public Task<ProviderResult<string?>> CommitAllAsync(WorkingCopyRef copy, string message, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync<string?>(async () =>
        {
            var run = await InCopyAsync(copy,
                $"git add -A && if git diff --cached --quiet; then echo NONE; else git commit -q -m {Q(message)} && git rev-parse HEAD; fi", cancellationToken);
            var text = run.Trim();
            return text == "NONE" ? null : text.Split('\n').Last().Trim();
        });

    public Task<ProviderResult<CommitBundle>> FetchCommitsAsync(WorkingCopyRef copy, string sinceRevision, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () =>
        {
            var file = $"/ff/tmp/commits-{Guid.NewGuid():N}.bundle";
            var run = await InCopyAsync(copy,
                $"mkdir -p /ff/tmp && git rev-parse HEAD && git rev-list --count {Q(sinceRevision)}..HEAD && git bundle create -q {Q(file)} HEAD " +
                $"^{Q(sinceRevision)}", cancellationToken);
            var lines = run.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var bundle = await sandboxes().CopyOutAsync(copy.Sandbox, file, cancellationToken);
            // The file is of no more use, copied or not; one left behind harms nothing.
            await ProviderCall.RunAsync(() => InCopyAsync(copy, $"rm -f {Q(file)}", cancellationToken));
            return new CommitBundle(bundle.Unwrap(), lines[0].Trim(), int.Parse(lines[1].Trim(), System.Globalization.CultureInfo.InvariantCulture));
        });

    public Task<ProviderResult<string?>> MergeBaseAsync(RepoRef repo, string a, string b, CancellationToken cancellationToken) =>
        WithCacheAsync(repo, async (dir, env, op) =>
        {
            Task<bool> Present(string r) => PresentAsync(dir, r, env, cancellationToken);
            if (!await Present(a) || !await Present(b))
                await FetchAllAsync(dir, repo, env, cancellationToken);
            var run = await RunGitAsync(dir, ["merge-base", a, b], env, cancellationToken);
            return run.Exit switch
            {
                0 => run.Output.Trim(),
                1 when await Present(a) && await Present(b) => (string?)null,
                _ => throw ProviderCall.Failure("not_found", $"{a} or {b} is not on the remote: {FirstLine(run.Error)}"),
            };
        }, write: false, cancellationToken);

    public Task<ProviderResult<bool>> DescendsFromAsync(RepoRef repo, string revision, string ancestor, CancellationToken cancellationToken) =>
        WithCacheAsync(repo, async (dir, env, op) =>
        {
            if (!await PresentAsync(dir, revision, env, cancellationToken) || !await PresentAsync(dir, ancestor, env, cancellationToken))
                await FetchAllAsync(dir, repo, env, cancellationToken);
            var run = await RunGitAsync(dir, ["merge-base", "--is-ancestor", ancestor, revision], env, cancellationToken);
            return run.Exit switch
            {
                0 => true,
                1 => false,
                _ => throw ProviderCall.Failure("not_found", $"{revision} or {ancestor} is not on the remote: {FirstLine(run.Error)}"),
            };
        }, write: false, cancellationToken);

    public Task<ProviderResult<int>> CountCommitsAsync(WorkingCopyRef copy, string fromRevision, string toRevision, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(async () => int.Parse(
            (await InCopyAsync(copy, $"git rev-list --count {Q(fromRevision)}..{Q(toRevision)}", cancellationToken)).Trim(),
            System.Globalization.CultureInfo.InvariantCulture));

    public Task<ProviderResult<IReadOnlyList<string>>> ChangedFilesAsync(WorkingCopyRef copy, string fromRevision, string toRevision,
        CancellationToken cancellationToken) =>
        ProviderCall.RunAsync<IReadOnlyList<string>>(async () =>
            (await InCopyAsync(copy, $"git diff --name-only {Q(fromRevision)} {Q(toRevision)}", cancellationToken))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList());

    public Task<ProviderResult<IReadOnlyList<string>>> FilesAtAsync(WorkingCopyRef copy, string revision, IReadOnlyList<string> paths,
        CancellationToken cancellationToken) =>
        ProviderCall.RunAsync<IReadOnlyList<string>>(async () =>
        {
            if (paths.Count == 0)
                return [];
            var run = await InCopyAsync(copy, $"git ls-tree -r --name-only {Q(revision)} -- {string.Join(' ', paths.Select(Q))}", cancellationToken);
            var present = run.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
            return paths.Where(present.Contains).ToList();
        });

    public Task<ProviderResult<PushResult>> PushAsync(RepoRef repo, string reference, string revision, CommitBundle? commits, string? expectedOldRevision,
        CancellationToken cancellationToken) =>
        WithCacheAsync(repo, async (dir, env, op) =>
        {
            Task<bool> Present() => PresentAsync(dir, revision, env, cancellationToken);
            if (!await Present())
                // The revision, or the bundle's prerequisite (the reference's old revision or the branch the step
                // started from), may be on the remote only: fetch it, so a fresh cache works too.
                await FetchAllAsync(dir, repo, env, cancellationToken);
            if (commits is not null && !await Present())
            {
                var file = Path.Combine(dir, $"push-{Guid.NewGuid():N}.bundle");
                try
                {
                    await using (var source = (await store().GetAsync(commits.Bundle, cancellationToken)).Unwrap())
                    await using (var target = File.Create(file))
                        await source.CopyToAsync(target, cancellationToken);
                    await GitAsync(dir, ["fetch", "--no-tags", file, $"+HEAD:{op}/pushed"], env, "unbundle the commits", cancellationToken);
                }
                finally
                {
                    File.Delete(file);
                }
            }

            var lease = $"--force-with-lease={reference}:{expectedOldRevision ?? ""}";
            var push = await RunGitAsync(dir, ["push", "--porcelain", lease, UrlOf(repo), $"{revision}:{reference}"], env, cancellationToken);
            var text = push.Output + push.Error;
            if (push.Exit != 0)
                throw Moved(text)
                    ? ProviderCall.Failure("base_moved", $"{reference} is not at {expectedOldRevision ?? "nothing"}")
                    : ProviderCall.Failure(Classify(text, "rejected"), $"the push to {reference} failed: {FirstLine(text)}");

            // Git skips the lease when the reference is already at the revision ("=", up to date): the reference
            // was not where the caller expected unless the caller expected exactly that.
            if (push.Output.Split('\n').Any(l => l.StartsWith("=\t", StringComparison.Ordinal)) && expectedOldRevision != revision)
                throw ProviderCall.Failure("base_moved", $"{reference} is not at {expectedOldRevision ?? "nothing"}");
            return new PushResult(reference, expectedOldRevision, revision);
        }, write: true, cancellationToken);

    /// <summary>
    /// The merge is built in the cache with <c>git merge-tree --write-tree</c> and <c>git commit-tree</c>, so no
    /// working tree is needed, then pushed expecting the work branch's revision.
    /// </summary>
    public Task<ProviderResult<CatchUpResult>> CatchUpAsync(RepoRef repo, string parentReference, string workReference, string expectedWorkRevision,
        string message, CancellationToken cancellationToken) =>
        WithCacheAsync(repo, async (dir, env, op) =>
        {
            await FetchAsync(dir, repo, env, cancellationToken, (parentReference, $"{op}/parent"), (workReference, $"{op}/work"));
            var parent = await RevParseAsync(dir, $"{op}/parent", env, cancellationToken);
            var work = await RevParseAsync(dir, $"{op}/work", env, cancellationToken);
            if (parent is null || work is null)
                throw ProviderCall.Failure("internal_error", "the fetched references do not resolve in the cache");

            if (await IsAncestorAsync(dir, parent, work, env, cancellationToken))
                return new CatchUpResult(work != expectedWorkRevision, work, parent, []);
            if (work != expectedWorkRevision)
                throw ProviderCall.Failure("base_moved", $"{workReference} is not at {expectedWorkRevision}");

            var merge = await RunGitAsync(dir, ["merge-tree", "--write-tree", "--name-only", "--no-messages", work, parent], env, cancellationToken);
            var lines = merge.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
            if (merge.Exit == 1)
                return new CatchUpResult(false, work, parent, lines.Skip(1).Distinct(StringComparer.Ordinal).ToList());
            if (merge.Exit != 0 || lines.Count == 0)
                throw ProviderCall.Failure("validation_failed", $"git could not merge {parentReference} into {workReference}: {FirstLine(merge.Error)}");

            var commit = await CommitTreeAsync(dir, lines[0], [work, parent], message, env, cancellationToken);
            await LeasePushAsync(dir, repo, workReference, commit, work, env, cancellationToken);
            return new CatchUpResult(true, commit, parent, []);
        }, write: true, cancellationToken);

    /// <summary>
    /// The already-landed check runs before anything else, and again when the push is refused or its answer is lost, so
    /// a merge that landed is reported as merged, never as a failure.
    /// </summary>
    public Task<ProviderResult<MergeResult>> MergeAsync(RepoRef repo, string testedRevision, string targetReference, string expectedTargetRevision,
        string method, string message, string key, CancellationToken cancellationToken) =>
        WithCacheAsync(repo, async (dir, env, op) =>
        {
            if (method is not (MergeMethods.Merge or MergeMethods.Squash))
                throw ProviderCall.Failure("validation_failed", $"unknown merge method '{method}'");
            await FetchAsync(dir, repo, env, cancellationToken, (targetReference, $"{op}/target"));
            if (!await PresentAsync(dir, testedRevision, env, cancellationToken))
                await FetchAllAsync(dir, repo, env, cancellationToken);
            if (!await PresentAsync(dir, testedRevision, env, cancellationToken))
                throw ProviderCall.Failure("not_found", $"{testedRevision} is not on the remote");
            var target = await RevParseAsync(dir, $"{op}/target", env, cancellationToken);
            if (target is null)
                throw ProviderCall.Failure("internal_error", "the fetched target does not resolve in the cache");

            if (await LandedAsync(dir, testedRevision, target, key, env, cancellationToken))
                return new MergeResult(target, null, method, AlreadyMerged: true);
            if (target != expectedTargetRevision)
                throw ProviderCall.Failure("base_moved", $"{targetReference} is not at {expectedTargetRevision}");
            // From here the target is the expected revision.
            if (!await IsAncestorAsync(dir, expectedTargetRevision, testedRevision, env, cancellationToken))
                throw ProviderCall.Failure("base_moved", $"{testedRevision} does not contain {targetReference}'s {expectedTargetRevision}; catch up first");

            string[] parents = method == MergeMethods.Squash ? [expectedTargetRevision] : [expectedTargetRevision, testedRevision];
            var commit = await CommitTreeAsync(dir, testedRevision + "^{tree}", parents, $"{message.TrimEnd()}\n\n{MergeTrailer}{key}", env, cancellationToken);
            try
            {
                await LeasePushAsync(dir, repo, targetReference, commit, expectedTargetRevision, env, cancellationToken);
                return new MergeResult(commit, expectedTargetRevision, method, AlreadyMerged: false);
            }
            catch (ProviderException)
            {
                // The push was refused or its answer lost: read the target again before calling it a failure. If it cannot be
                // read, the push's failure is the one to report.
                if (!(await ProviderCall.RunAsync(() => FetchAsync(dir, repo, env, cancellationToken, (targetReference, $"{op}/target")))).Ok)
                    throw;
                var now = await RevParseAsync(dir, $"{op}/target", env, cancellationToken);
                if (now == commit)
                    return new MergeResult(commit, target, method, AlreadyMerged: false);
                if (now is not null && await LandedAsync(dir, testedRevision, now, key, env, cancellationToken))
                    return new MergeResult(now, null, method, AlreadyMerged: true);
                throw;
            }
        }, write: true, cancellationToken);

    public const string MergeTrailer = "Feature-Flow-Merge: ";

    /// <summary>Tests only: runs just before a catch-up or merge pushes, with the reference, so a test can move it in between.</summary>
    internal Func<string, Task>? BeforePushForTests { get; init; }

    /// <summary>The author and committer of the commits the engine makes (catch-up and merge commits).</summary>
    public static readonly IReadOnlyDictionary<string, string> EngineIdentity = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = "Feature Flow",
        ["GIT_AUTHOR_EMAIL"] = "feature-flow@users.noreply.github.com",
        ["GIT_COMMITTER_NAME"] = "Feature Flow",
        ["GIT_COMMITTER_EMAIL"] = "feature-flow@users.noreply.github.com",
    };

    /// <summary>
    /// Whether the change landed on <paramref name="target"/>: it contains the tested revision, or a commit carrying the
    /// key's trailer whose tree is exactly the tested revision's. The tree is what makes the trailer evidence: anyone can
    /// write a trailer (an agent's commit merged earlier), but no one can make a commit with the tested tree before the
    /// tested revision exists.
    /// </summary>
    static async Task<bool> LandedAsync(string dir, string tested, string target, string key, IReadOnlyDictionary<string, string> env,
        CancellationToken cancellationToken)
    {
        if (await IsAncestorAsync(dir, tested, target, env, cancellationToken))
            return true;
        var tree = await RevParseTreeAsync(dir, tested, env, cancellationToken);
        if (tree is null)
            return false;
        // --grep narrows the walk cheaply; the trailer is then compared exactly, so key "a-1" never matches "a-10".
        var log = await TryGitAsync(dir, ["log", "-F", "--grep=" + MergeTrailer + key,
            "--format=%T%x02%(trailers:key=Feature-Flow-Merge,valueonly,separator=%x00)%x01", target], env, cancellationToken);
        return log is not null
            && log.Output.Split('\u0001').Select(entry => entry.Trim().Split('\u0002'))
                .Any(parts => parts.Length == 2 && parts[0] == tree && parts[1].Split('\0', '\n').Any(v => v.Trim() == key));
    }

    static async Task<string?> RevParseTreeAsync(string dir, string revision, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken) =>
        (await TryGitAsync(dir, ["rev-parse", "--verify", "-q", revision + "^{tree}"], env, cancellationToken))?.Output.Trim();

    /// <summary>
    /// Fetches every branch and engine reference, for a revision that may be on the remote only; what reads the
    /// revision next reports one that is not.
    /// </summary>
    Task FetchAllAsync(string dir, RepoRef repo, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken) =>
        TryGitAsync(dir, ["fetch", "--no-tags", UrlOf(repo), "+refs/heads/*:refs/ff-cache/heads/*", "+refs/feature-flow/*:refs/ff-cache/ff/*"], env,
            cancellationToken);

    async Task FetchAsync(string dir, RepoRef repo, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken,
        params (string Remote, string Local)[] references)
    {
        var arguments = new List<string> { "fetch", "--no-tags", UrlOf(repo) };
        arguments.AddRange(references.Select(r => $"+{r.Remote}:{r.Local}"));
        var run = await RunGitAsync(dir, arguments, env, cancellationToken);
        if (run.Exit != 0 && (run.Error + run.Output).Contains("couldn't find remote ref", StringComparison.Ordinal))
            throw ProviderCall.Failure("not_found", $"{string.Join(" or ", references.Select(r => r.Remote))} does not exist: {FirstLine(run.Error)}");
        Succeeded(run, "fetch");
    }

    /// <summary>Pushes expecting <paramref name="reference"/> to be at <paramref name="expected"/>; the remote refuses it otherwise.</summary>
    async Task LeasePushAsync(string dir, RepoRef repo, string reference, string revision, string expected, IReadOnlyDictionary<string, string> env,
        CancellationToken cancellationToken)
    {
        if (BeforePushForTests is { } before)
            await before(reference);
        var push = await RunGitAsync(dir, ["push", "--porcelain", $"--force-with-lease={reference}:{expected}", UrlOf(repo), $"{revision}:{reference}"],
            env, cancellationToken);
        if (push.Exit == 0)
            return;
        var text = push.Output + push.Error;
        throw Moved(text)
            ? ProviderCall.Failure("base_moved", $"{reference} is not at {expected}")
            : ProviderCall.Failure(Classify(text, "rejected"), $"the push to {reference} failed: {RefusalOf(text)}");
    }

    /// <summary>
    /// Why the remote refused a push, for the person who must act on it: what the remote said (its <c>remote:</c> lines, such as
    /// GitHub's branch protection rules), else git's own line for the reference, else its first line.
    /// </summary>
    static string RefusalOf(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        var said = string.Join(" ", lines.Where(l => l.StartsWith("remote:", StringComparison.Ordinal)).Select(l => l["remote:".Length..].Trim())
            .Where(l => l.Length > 0));
        return said.Length > MaxRefusalLength ? said[..MaxRefusalLength] + "..."
            : said.Length > 0 ? said
            : lines.FirstOrDefault(l => l.StartsWith('!')) ?? FirstLine(text);
    }

    const int MaxRefusalLength = 1000;

    static async Task<string> CommitTreeAsync(string dir, string tree, IReadOnlyList<string> parents, string message,
        IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "commit-tree", tree };
        foreach (var p in parents)
            arguments.AddRange(["-p", p]);
        arguments.AddRange(["-m", message]);
        var withIdentity = new Dictionary<string, string>(env);
        foreach (var (k, v) in EngineIdentity)
            withIdentity[k] = v;
        return (await GitAsync(dir, arguments, withIdentity, "make the commit", cancellationToken)).Output.Trim();
    }

    static async Task<string?> RevParseAsync(string dir, string reference, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken) =>
        (await TryGitAsync(dir, ["rev-parse", "--verify", "-q", reference + "^{commit}"], env, cancellationToken))?.Output.Trim();

    static async Task<bool> PresentAsync(string dir, string revision, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken) =>
        await TryGitAsync(dir, ["cat-file", "-e", revision + "^{commit}"], env, cancellationToken) is not null;

    static async Task<bool> IsAncestorAsync(string dir, string ancestor, string revision, IReadOnlyDictionary<string, string> env,
        CancellationToken cancellationToken) =>
        await TryGitAsync(dir, ["merge-base", "--is-ancestor", ancestor, revision], env, cancellationToken) is not null;

    static bool Moved(string text) =>
        text.Contains("stale info", StringComparison.Ordinal) || text.Contains("[rejected]", StringComparison.Ordinal)
        || text.Contains("fetch first", StringComparison.Ordinal) || text.Contains("cannot lock ref", StringComparison.Ordinal);

    /// <summary>
    /// Runs <paramref name="work"/> on the repository's cached bare clone, one operation at a time per clone (a static
    /// gate per path: the clones are this process's own, <see cref="CacheFolder"/>). Each operation gets its own scratch
    /// references under <c>refs/ff-cache/op/&lt;guid&gt;</c>, deleted afterwards.
    /// </summary>
    Task<ProviderResult<T>> WithCacheAsync<T>(RepoRef repo, Func<string, IReadOnlyDictionary<string, string>, string, Task<T>> work, bool write,
        CancellationToken cancellationToken) =>
        RunWithCredentialAsync(fresh => WithCacheOnceAsync(repo, work, write, fresh, cancellationToken), cancellationToken);

    /// <summary>
    /// A public method that reaches the remote: with a broker, an operation refused as a configuration fault runs once more
    /// with a freshly issued credential (<see cref="ProviderCall.WithFreshCredentialAsync"/>). A refused push changed nothing,
    /// so running the operation again is safe.
    /// </summary>
    internal Task<ProviderResult<T>> RunWithCredentialAsync<T>(Func<bool, Task<T>> operation, CancellationToken cancellationToken) =>
        ProviderCall.RunAsync(() => broker() is null
            ? operation(false)
            : ProviderCall.WithFreshCredentialAsync(operation, FreshCredentialDelay, hint: null, cancellationToken));

    /// <summary>The wait before the fresh-credential retry. Tests shorten it.</summary>
    public TimeSpan FreshCredentialDelay { get; init; } = ProviderError.FreshCredentialDelay;

    async Task<T> WithCacheOnceAsync<T>(RepoRef repo, Func<string, IReadOnlyDictionary<string, string>, string, Task<T>> work, bool write,
        bool fresh, CancellationToken cancellationToken)
    {
        OperationTimeout.Value = CommandTimeout;
        var env = await EnvironmentAsync(repo, write, fresh, cancellationToken);
        var dir = Path.GetFullPath(CacheOf(repo));
        var gate = Gates.GetOrAdd(dir, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            EnsureCache();
            // GIT_DIR names the bare clone explicitly, so git works where safe.bareRepository is "explicit".
            var withDir = new Dictionary<string, string>(env) { ["GIT_DIR"] = dir };
            if (!Directory.Exists(Path.Combine(dir, "objects")))
            {
                Directory.CreateDirectory(dir);
                await GitAsync(dir, ["init", "-q", "--bare"], withDir, "create the cache", cancellationToken);
            }

            var op = $"refs/ff-cache/op/{Guid.NewGuid():N}";
            try
            {
                return await work(dir, withDir, op);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                // The worker's disk or a pipe to git failed: infrastructure, never an exception out of the provider.
                throw ProviderCall.Failure("internal_error", $"the clone cache failed: {e.Message}");
            }
            finally
            {
                if (await TryGitAsync(dir, ["for-each-ref", "--format=delete %(refname)", op + "/"], withDir, CancellationToken.None)
                    is { Output.Length: > 0 } scratch)
                    await TryGitAsync(dir, ["update-ref", "--stdin"], withDir, CancellationToken.None, scratch.Output);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ProviderCall.Failure("internal_error", $"the clone cache failed: {e.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The environment that gives <c>git</c> the engine's credential for an HTTPS remote: an authorisation header in
    /// <c>GIT_CONFIG_*</c> variables, so the token is in no command line, URL or file. A local remote needs none.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, string>> EnvironmentAsync(RepoRef repo, bool write, bool fresh, CancellationToken cancellationToken)
    {
        var config = new List<(string Key, string Value)>(Isolation);
        if (!UrlOf(repo).StartsWith("https://", StringComparison.Ordinal) || broker() is not { } credentialBroker)
            return IsolatedEnvironment(config);
        var cacheKey = $"{repo.FullName}|{write}";
        if (fresh || !credentials.TryGetValue(cacheKey, out var credential) || credential.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes(5))
        {
            var issued = (await credentialBroker.IssueAsync(Actor.Engine, "github",
                write ? CredentialScope.Write(repo.FullName) : CredentialScope.Read(repo.FullName),
                TimeSpan.FromHours(1), cancellationToken)).Unwrap();
            credentials[cacheKey] = credential = issued;
        }

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + credential.Secret));
        config.Add(("http.extraHeader", "AUTHORIZATION: basic " + basic));
        return IsolatedEnvironment(config);
    }

    /// <summary>
    /// The engine's git reads no system or global configuration and no configuration passed down by the worker's own
    /// environment, so no credential helper (which could offer a person's credential after a 401), URL rewrite or hooks
    /// path of the worker's user reaches it.
    /// </summary>
    static readonly (string Key, string Value)[] Isolation = [("credential.helper", ""), ("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null")];

    static Dictionary<string, string> IsolatedEnvironment(IReadOnlyList<(string Key, string Value)> config)
    {
        var env = new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            ["GIT_CONFIG_PARAMETERS"] = "",
            ["GIT_CONFIG_COUNT"] = config.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        for (var i = 0; i < config.Count; i++)
        {
            env[$"GIT_CONFIG_KEY_{i}"] = config[i].Key;
            env[$"GIT_CONFIG_VALUE_{i}"] = config[i].Value;
        }

        return env;
    }

    Task<string> InCopyAsync(WorkingCopyRef copy, string script, CancellationToken cancellationToken) =>
        ShAsync(copy.Sandbox, new SandboxCommand(["sh", "-c", script], null, copy.Path), $"vcs/{Guid.NewGuid():N}", cancellationToken);

    /// <summary>The output of a command in the sandbox that must exit 0.</summary>
    async Task<string> ShAsync(SandboxHandle sandbox, SandboxCommand command, string key, CancellationToken cancellationToken)
    {
        var (exit, output) = (await sandboxes().RunAsync(sandbox, command, key, cancellationToken)).Unwrap();
        return exit == 0 ? output : throw ProviderCall.Failure("validation_failed", $"git in the sandbox failed: {FirstLine(output)}");
    }

    public sealed record GitRun(int Exit, string Output, string Error);

    /// <summary>A git command that must exit 0; <paramref name="what"/> it does names it in the error.</summary>
    static async Task<GitRun> GitAsync(string directory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? env, string what,
        CancellationToken cancellationToken) =>
        Succeeded(await RunGitAsync(directory, arguments, env, cancellationToken), what);

    /// <summary>A git command whose failure of any kind is an answer too, as for a revision that is not in the clone: null unless it exited 0.</summary>
    static async Task<GitRun?> TryGitAsync(string directory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? env,
        CancellationToken cancellationToken, string? input = null) =>
        (await ProviderCall.RunAsync(() => RunGitAsync(directory, arguments, env, cancellationToken, input))).Value is { Exit: 0 } run ? run : null;

    /// <summary>Runs git to its end, whatever it exits with.</summary>
    static async Task<GitRun> RunGitAsync(string directory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? env,
        CancellationToken cancellationToken, string? input = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null,
            UseShellExecute = false,
        };
        foreach (var a in arguments)
            start.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? new Dictionary<string, string>())
            start.Environment[k] = v;
        var limit = OperationTimeout.Value ?? DefaultCommandTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        Process? process = null;
        try
        {
            process = Process.Start(start)!;
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input);
                process.StandardInput.Close();
            }

            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return new GitRun(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A hung git must not hold the clone's gate for ever.
            Kill(process);
            throw ProviderCall.Failure("timeout", $"git {arguments.FirstOrDefault()} did not finish in {limit.TotalSeconds:F0} s");
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw ProviderCall.Failure("unreachable", "git cannot be run: " + e.Message);
        }
        catch (IOException e)
        {
            Kill(process);
            throw ProviderCall.Failure("internal_error", "the pipe to git failed: " + e.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    static void Kill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// How long one git command may run before it is killed and the operation fails with <c>timeout</c>
    /// (infrastructure), so its clone's gate is released. Set it under the activity's timeout.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = DefaultCommandTimeout;

    static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The running operation's <see cref="CommandTimeout"/>, for the static git helpers.</summary>
    static readonly AsyncLocal<TimeSpan?> OperationTimeout = new();

    /// <summary>
    /// The run when it exited 0; otherwise its classified error is thrown. Git's message is kept to its first line,
    /// which never holds the header.
    /// </summary>
    static GitRun Succeeded(GitRun run, string what)
    {
        if (run.Exit == 0)
            return run;
        var text = run.Error + run.Output;
        throw ProviderCall.Failure(Classify(text, "validation_failed"), $"git could not {what}: {FirstLine(text)}");
    }

    /// <summary>
    /// The provider error reason for git's own messages. Credentials and HTTP refusals are checked first, because git
    /// reports them as "unable to access", which alone means the remote could not be reached.
    /// </summary>
    internal static string Classify(string text, string otherwise)
    {
        if (text.Contains("Authentication failed", StringComparison.Ordinal) || text.Contains("error: 401", StringComparison.Ordinal))
            return "unauthenticated";
        if (text.Contains("error: 403", StringComparison.Ordinal))
            return "forbidden";
        if (text.Contains("error: 429", StringComparison.Ordinal))
            return "rate_limited";
        return Unreachable(text) ? "unreachable" : otherwise;
    }

    static bool Unreachable(string text) =>
        text.Contains("Could not resolve host", StringComparison.Ordinal) || text.Contains("Connection refused", StringComparison.Ordinal)
        || text.Contains("Operation timed out", StringComparison.Ordinal) || text.Contains("unable to access", StringComparison.Ordinal)
        || text.Contains("Connection reset", StringComparison.Ordinal) || text.Contains("early EOF", StringComparison.Ordinal)
        || text.Contains("RPC failed", StringComparison.Ordinal);

    static string FirstLine(string text) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    static string Q(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
}

/// <summary>The factories of this package, by type and kind, for a host to register.</summary>
public static class GitProviders
{
    public static IReadOnlyList<ProviderFactory> Factories { get; } =
    [
        new("vcs", "git", ["remote", "cache"], c => new GitVcs(
            c.Setting("remote") ?? "https://github.com/{repo}.git",
            c.PathSetting("cache") ?? Path.Combine(Path.GetTempPath(), "feature-flow-clones"),
            () => c.Provider("sandbox") as ISandboxProvider
                ?? throw new InvalidOperationException("the Git provider needs a sandbox provider for working copies"),
            () => c.Provider("artifact_store") as IArtifactStoreProvider ?? throw new InvalidOperationException("the Git provider needs an artifact store"),
            () => c.Provider("credential_broker") as ICredentialBroker)),
    ];
}
