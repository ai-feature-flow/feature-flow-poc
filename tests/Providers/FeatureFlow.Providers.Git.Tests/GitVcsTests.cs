using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Git.Tests;

/// <summary>Behaviour of the Git provider beyond the VCS contract, over local bare repositories.</summary>
public sealed class GitVcsTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ff-git-tests-" + Guid.NewGuid().ToString("N"));
    readonly RepoRef repo = new("ai-feature-flow/race");
    readonly BareRepository remote;

    public GitVcsTests() => remote = new BareRepository(Path.Combine(root, "remotes"), repo.FullName);

    public void Dispose()
    {
        TestFolders.Delete(root);
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A worker of its own: the provider with its own clone cache.</summary>
    GitVcs Worker(string name, Func<string, Task>? beforePush = null) => new(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(root, "cache-" + name),
        () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null) { BeforePushForTests = beforePush };

    /// <summary>
    /// DR18. Two workers run the same merge at once (a retried activity): the remote holds each push in a hook, so the
    /// second worker reads the target before the first push lands and its own push is refused. Re-reading the target
    /// after the refusal finds the change landed, so both report success and the change lands once.
    /// </summary>
    [Fact]
    public async Task Two_workers_running_the_same_merge_land_it_once_and_both_succeed()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");
        var hook = Path.Combine(remote.Path, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\ncat > /dev/null\nsleep 3\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var committed = new TaskCompletionSource();
        var first = Worker("a", _ => { committed.TrySetResult(); return Task.CompletedTask; })
            .MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-race", Ct);
        // The second starts over a second after the first's commit, so the two merge commits differ in their timestamps;
        // identical commits would land as one push.
        await Task.WhenAny(committed.Task, first);
        await Task.Delay(TimeSpan.FromMilliseconds(1100), Ct);
        var second = Worker("b").MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-race", Ct);
        var results = await Task.WhenAll(first, second);

        Assert.All(results, r => Assert.True(r.Ok, $"{r.Error?.Reason}: {r.Error?.Message}"));
        Assert.Equal([false, true], results.Select(r => r.Value!.AlreadyMerged).Order());
        Assert.Equal([results[0].Value!.Revision], remote.FirstParents(target, "refs/heads/main"));
    }

    /// <summary>
    /// The catch-up's expected-revision push: someone pushes to the work branch after the provider fetched it and
    /// before it pushes the merge. The push is refused, and their commit stays.
    /// </summary>
    [Fact]
    public async Task A_catch_up_whose_work_branch_moves_before_its_push_is_refused_and_loses_nothing()
    {
        var work = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "ours" }, from: "refs/heads/main");
        remote.Commit("refs/heads/main", new Dictionary<string, string?> { ["b.txt"] = "theirs" });
        string? theirs = null;
        var vcs = new GitVcs(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(root, "cache"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null)
        {
            BeforePushForTests = reference =>
            {
                theirs ??= remote.Commit(reference, new Dictionary<string, string?> { ["c.txt"] = "pushed meanwhile" });
                return Task.CompletedTask;
            },
        };

        var result = await vcs.CatchUpAsync(repo, "refs/heads/main", "refs/heads/ff/work", work, "catch up", Ct);

        Assert.Equal("base_moved", result.Error?.Reason);
        Assert.Equal(theirs, remote.Resolve("refs/heads/ff/work"));
    }

    /// <summary>
    /// The review's finding 2, within a process: instances in one process share its cache folder (LOG 147). Two instances
    /// on one cache root run catch-ups of different branches at once, ten rounds: each must report its own branch, and
    /// no scratch reference may be left.
    /// </summary>
    [Fact]
    public async Task Two_instances_sharing_a_cache_run_concurrent_operations_without_reading_each_others_references()
    {
        var shared = Path.Combine(root, "shared-cache");
        GitVcs Instance() => new(BareRepository.Template(Path.Combine(root, "remotes")), shared,
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null);
        var (a, b) = (Instance(), Instance());
        Assert.Equal(a.CacheFolder, b.CacheFolder);
        var heads = new Dictionary<string, string>();
        foreach (var branch in new[] { "ff/b0", "ff/b1" })
            heads[branch] = remote.Commit("refs/heads/" + branch, new Dictionary<string, string?> { [branch.Replace('/', '-') + ".txt"] = branch }, from: "refs/heads/main");

        for (var round = 0; round < 10; round++)
        {
            remote.Commit("refs/heads/main", new Dictionary<string, string?> { [$"main-{round}.txt"] = $"{round}" });
            var results = await Task.WhenAll(
                a.CatchUpAsync(repo, "refs/heads/main", "refs/heads/ff/b0", heads["ff/b0"], "catch up", Ct),
                b.CatchUpAsync(repo, "refs/heads/main", "refs/heads/ff/b1", heads["ff/b1"], "catch up", Ct));
            foreach (var (branch, result) in new[] { "ff/b0", "ff/b1" }.Zip(results))
            {
                Assert.True(result.Ok, $"round {round}, {branch}: {result.Error?.Reason} {result.Error?.Message}");
                Assert.Equal(remote.Resolve("refs/heads/" + branch), result.Value!.WorkRevision);
                Assert.Equal(branch, remote.Read(result.Value.WorkRevision, branch.Replace('/', '-') + ".txt"));
                heads[branch] = result.Value.WorkRevision;
            }
        }

        Assert.Equal("", remote.GitIn(a.CacheFolder + "/ai-feature-flow_race.git", "for-each-ref", "refs/ff-cache/op/").Trim());
    }

    /// <summary>Each process keeps its clones in a folder of its own under the cache root, so no lock between processes is needed (LOG 147).</summary>
    [Fact]
    public void The_cache_folder_is_this_processs_own_under_the_root()
    {
        var vcs = Worker("own");

        Assert.Equal(Path.Combine(root, "cache-own"), Path.GetDirectoryName(vcs.CacheFolder));
        Assert.StartsWith($"p{Environment.ProcessId}-", Path.GetFileName(vcs.CacheFolder), StringComparison.Ordinal);
    }

    /// <summary>git's messages, as GitHub's HTTPS answers produce them, classed as docs/06 section 1.1 says (review finding 3).</summary>
    [Theory]
    [InlineData("remote: Invalid username or token.\nfatal: Authentication failed for 'https://github.com/o/r.git/'", "unauthenticated")]
    [InlineData("fatal: unable to access 'https://github.com/o/r.git/': The requested URL returned error: 401", "unauthenticated")]
    [InlineData("fatal: unable to access 'https://github.com/o/r.git/': The requested URL returned error: 403", "forbidden")]
    [InlineData("fatal: unable to access 'https://github.com/o/r.git/': The requested URL returned error: 429", "rate_limited")]
    [InlineData("fatal: unable to access 'https://github.com/o/r.git/': Could not resolve host: github.com", "unreachable")]
    [InlineData("error: RPC failed; curl 56 Recv failure: Connection reset by peer", "unreachable")]
    [InlineData("fatal: couldn't find remote ref refs/heads/x", "validation_failed")]
    public void Git_failures_are_classified(string stderr, string reason)
    {
        Assert.Equal(reason, GitVcs.Classify(stderr, "validation_failed"));
    }

    /// <summary>
    /// The merge's expected-revision push (review finding 4): a sibling's merge lands on the target after the provider
    /// read it and before it pushes. The push is refused with base_moved, and the sibling's merge stays.
    /// </summary>
    [Fact]
    public async Task A_merge_whose_target_moves_before_its_push_is_refused_and_loses_nothing()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");
        string? sibling = null;
        var vcs = new GitVcs(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(root, "cache"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null)
        {
            BeforePushForTests = reference =>
            {
                sibling ??= remote.Commit(reference, new Dictionary<string, string?> { ["sibling.txt"] = "a sibling merged" });
                return Task.CompletedTask;
            },
        };

        var result = await vcs.MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-lease", Ct);

        Assert.Equal("base_moved", result.Error?.Reason);
        Assert.Equal(sibling, remote.Resolve("refs/heads/main"));
    }

    /// <summary>A merge the remote refuses, as branch protection does, gives the remote's own reason, which a person is shown; nothing lands.</summary>
    [Fact]
    public async Task A_merge_the_remote_refuses_says_why_in_the_remotes_words()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");
        var hook = Path.Combine(remote.Path, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\ncat > /dev/null\necho 'error: GH006: Protected branch update failed for refs/heads/main.' >&2\necho 'error: Changes must be made through a pull request.' >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var merge = await Worker("a").MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-refused", Ct);

        Assert.Equal(("rejected", "the push to refs/heads/main failed: error: GH006: Protected branch update failed for refs/heads/main. error: Changes must be made through a pull request."),
            (merge.Error?.Reason, merge.Error?.Message));
        Assert.Equal(target, remote.Resolve("refs/heads/main"));
    }

    /// <summary>
    /// Review R6: a hung git command (here a push held by the remote's hook) is killed after the command timeout; the
    /// operation fails with timeout (infrastructure) and the cache's lock is free for the next one.
    /// </summary>
    [Fact]
    public async Task A_hung_git_command_times_out_and_releases_the_cache()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");
        var hook = Path.Combine(remote.Path, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\ncat > /dev/null\nsleep 20\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var vcs = new GitVcs(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(root, "cache"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null) { CommandTimeout = TimeSpan.FromSeconds(2) };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var merge = await vcs.MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-hung", Ct);

        Assert.Equal("timeout", merge.Error?.Reason);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        File.Delete(hook);
        Assert.True((await vcs.DescendsFromAsync(repo, tested, target, Ct)).Unwrap());
    }

    /// <summary>The PR 6 re-check: an IO or socket failure inside an operation comes back as infrastructure, never as an exception.</summary>
    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    [InlineData("socket")]
    public async Task An_io_failure_inside_an_operation_is_infrastructure_not_an_exception(string kind)
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");
        Exception failure = kind switch
        {
            "io" => new IOException("disk full"),
            "access" => new UnauthorizedAccessException("read-only cache"),
            _ => new System.Net.Sockets.SocketException(),
        };
        var vcs = new GitVcs(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(root, "cache"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null)
        {
            BeforePushForTests = _ => throw failure,
        };

        var result = await vcs.MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "merge", "key-io", Ct);

        Assert.Equal(ProviderErrorClass.Infrastructure, result.Error?.Class);
    }

    [Fact]
    public async Task A_cache_that_cannot_be_created_is_infrastructure_not_an_exception()
    {
        var blocked = Path.Combine(root, "a-file");
        File.WriteAllText(blocked, "not a folder");
        var vcs = new GitVcs(BareRepository.Template(Path.Combine(root, "remotes")), Path.Combine(blocked, "cache"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(), () => null);

        Assert.Equal(ProviderErrorClass.Infrastructure, (await vcs.ResolveAsync(repo, "refs/heads/main", Ct)).Error?.Class);
        Assert.Equal(ProviderErrorClass.Infrastructure, (await vcs.CheckAsync(Ct)).Error?.Class);
    }

    [Fact]
    public async Task A_catch_up_of_a_missing_branch_is_not_found()
    {
        var result = await Worker("a").CatchUpAsync(repo, "refs/heads/main", "refs/heads/ff/none", "0000000000000000000000000000000000000000", "catch up", Ct);
        Assert.Equal("not_found", result.Error?.Reason);
    }

    [Fact]
    public async Task An_unknown_merge_method_is_refused()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var result = await Worker("a").MergeAsync(repo, target, "refs/heads/main", target, "rebase", "merge", "key", Ct);
        Assert.Equal("validation_failed", result.Error?.Reason);
    }

    [Fact]
    public async Task Merge_commits_carry_the_key_as_a_trailer_and_the_engines_identity()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "tested" }, from: "refs/heads/main");

        var merged = (await Worker("a").MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Merge, "Merge ticket T-1", "run-1/merge/1", Ct)).Unwrap();

        Assert.Equal([target, tested], remote.Parents(merged.Revision));
        Assert.Equal("run-1/merge/1", remote.Git("log", "-1", "--format=%(trailers:key=Feature-Flow-Merge,valueonly)", merged.Revision).Trim());
        Assert.Equal("Feature Flow", remote.Git("log", "-1", "--format=%an", merged.Revision).Trim());
    }

    /// <summary>
    /// The review's probe (finding 1): run 1 merges an agent's commit whose message carries run 2's merge key as a
    /// trailer. Run 2's merge must still land its change, not report it already merged.
    /// </summary>
    [Fact]
    public async Task A_trailer_forged_by_an_earlier_merge_does_not_count_as_landed()
    {
        var start = remote.Resolve("refs/heads/main")!;
        var forged = remote.Commit("refs/heads/ff/run-1", new Dictionary<string, string?> { ["agent.txt"] = "x" }, from: "refs/heads/main",
            message: "An agent's commit\n\nFeature-Flow-Merge: run-2/scm.merge/1");
        var first = (await Worker("a").MergeAsync(repo, forged, "refs/heads/main", start, MergeMethods.Merge, "merge run 1", "run-1/scm.merge/1", Ct)).Unwrap();
        var tested = remote.Commit("refs/heads/ff/run-2", new Dictionary<string, string?> { ["run2.txt"] = "run 2" }, from: first.Revision);

        var second = (await Worker("a").MergeAsync(repo, tested, "refs/heads/main", first.Revision, MergeMethods.Squash, "merge run 2", "run-2/scm.merge/1", Ct)).Unwrap();

        Assert.False(second.AlreadyMerged, "run 2 was reported merged but nothing landed");
        Assert.Equal("run 2", remote.Read("refs/heads/main", "run2.txt"));
    }

    [Fact]
    public async Task A_key_that_only_prefixes_a_landed_key_is_not_already_merged()
    {
        var target = remote.Resolve("refs/heads/main")!;
        var tested = remote.Commit("refs/heads/ff/work", new Dictionary<string, string?> { ["a.txt"] = "1" }, from: "refs/heads/main");
        var landed = (await Worker("a").MergeAsync(repo, tested, "refs/heads/main", target, MergeMethods.Squash, "squash", "key-10", Ct)).Unwrap();
        var next = remote.Commit("refs/heads/ff/other", new Dictionary<string, string?> { ["b.txt"] = "2" }, from: landed.Revision);

        var result = (await Worker("a").MergeAsync(repo, next, "refs/heads/main", landed.Revision, MergeMethods.Squash, "squash", "key-1", Ct)).Unwrap();

        Assert.False(result.AlreadyMerged);
    }
}
