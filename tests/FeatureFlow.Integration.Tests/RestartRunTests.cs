using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Integration.Tests;

/// <summary>
/// An ended run restarted from a step on a Temporal dev server (docs/05 section 5): the new run goes on from what the ended
/// one left, with its artifacts, work branch, pull request and child runs, and runs only the steps from there.
/// </summary>
[Trait("Category", "Integration")]
public class RestartRunTests
{
    static readonly string[] Library = [Path.Combine(Harness.TestLibraries, "m7steer")];
    const string Repo = "acme/api";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<string> RestartAsync(Harness h, string id, string? step)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", await File.ReadAllTextAsync(h.TokenFile, Ct));
        using var response = await http.PostAsJsonAsync($"{h.Api}/runs/{id}/restart", new { step_id = step, reason = "the cause is mended" }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonNode.Parse(body)!["run_id"]!.ToString();
    }

    static async Task EndsAsync(Harness h, string id, string status)
    {
        var (_, end, error) = h.Cli("wait", id, "--timeout", "90");
        Assert.True(end.Trim() == $"run {id} {status}", end + error + (await h.ShowAsync(id)).ToJsonString());
    }

    static async Task StartedAsync(Harness h, string id, string step)
    {
        for (var until = DateTime.UtcNow.AddSeconds(60); !Harness.StartedSteps(await h.ShowAsync(id)).Contains(step); await Task.Delay(100, Ct))
            Assert.True(DateTime.UtcNow < until, $"{step} did not start");
    }

    [Fact]
    public async Task An_aborted_run_goes_on_from_the_chosen_step_as_a_new_run_and_that_one_can_be_re_run()
    {
        await using var h = await Harness.StartAsync("restart", """{ "steer_line:review": [{ outcome: rejected }, { outcome: accepted }] }""", libraries: Library);
        var old = h.Start("m7steer:templates/steer_line", "--repo", Repo);
        Assert.NotNull(await h.WaitForWaitAsync(old, TimeSpan.FromSeconds(60)));
        Assert.Equal(0, h.Cli("abort", old).Exit);
        await EndsAsync(h, old, "aborted");

        var next = await RestartAsync(h, old, "review");
        await EndsAsync(h, next, "completed");

        // Only the chosen step and those after it ran, as further executions of the same plan.
        var view = await h.ShowAsync(next);
        Assert.Equal(["review", "ship"], Harness.StartedSteps(view));
        Assert.Equal(old, view["run"]!["restarted_from"]!.ToString());
        Assert.Equal(next, (await h.ShowAsync(old))["run"]!["restarted_as"]!.ToString());
        // The steps before it show their artifacts under the new run too.
        Assert.Equal(await h.PromptsAsync(old, "build", 1), await h.PromptsAsync(next, "build", 1));
        Assert.NotEmpty(await h.PromptsAsync(next, "build", 1));
        Assert.Contains("the cause is mended", Assert.Single(await h.PromptsAsync(next, "review", 2)));

        // Re-run: the same from the first step. Of two requests at once, one starts it.
        var requests = new[] { RestartAsync(h, next, null), RestartAsync(h, next, null) };
        await Task.WhenAny(Task.WhenAll(requests), Task.Delay(TimeSpan.FromSeconds(30), Ct));
        var again = await Assert.Single(requests, r => r.IsCompletedSuccessfully);
        Assert.Contains("already restarted", Assert.Single(requests, r => r.IsFaulted).Exception!.InnerException!.Message);
        await EndsAsync(h, again, "completed");
        Assert.Equal(["prepare", "build", "review", "ship"], Harness.StartedSteps(await h.ShowAsync(again)));
        foreach (var id in new[] { old, next, again })
            Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }

    [Fact]
    public async Task A_restarted_run_keeps_its_work_branch_and_open_pull_request_and_its_ended_child_runs()
    {
        var world = $"it-restart-{Guid.NewGuid():N}";
        var forge = InMemoryForge.Named(world);
        var repo = forge.CreateRepository(Repo, new Dictionary<string, string> { ["src/App.cs"] = "class App {}\n" });
        forge.Protect(repo, new BranchProtection("main", true, true, 1, []));
        forge.Commit(repo, "refs/heads/ff/steer-pr", new Dictionary<string, string?> { ["src/App.cs"] = "class App { }\n" });
        await using var h = await Harness.StartAsync("restartpr", """{ "steer_pr:hold": [{ delay_from: wait_ms }, {}], "steer_pr_parent:hold": [{ delay_from: wait_ms }, {}] }""",
            without: ["vcs", "code_host", "ci"], libraries: Library,
            providers: string.Join("\n", new[] { "vcs", "code_host", "ci" }.Select(t => $"  {t}: {{ instances: {{ memory: {{ world: {world} }} }} }}")));

        static List<string> PullRequests(JsonNode view) => view["pull_requests"]!.AsArray().Select(p => p!["number"]!.ToString()).ToList();

        // A run whose first step opened a pull request, run again from the start: it goes on with the same one.
        var old = h.Start("m7steer:templates/steer_pr", "--param", "wait_ms=4000", "--repo", Repo);
        await StartedAsync(h, old, "hold");
        Assert.Equal(0, h.Cli("abort", old).Exit);
        await EndsAsync(h, old, "aborted");
        var next = await RestartAsync(h, old, null);
        await EndsAsync(h, next, "completed");
        Assert.Equal(["open", "note", "hold"], Harness.StartedSteps(await h.ShowAsync(next)));
        var number = Assert.Single(PullRequests(await h.ShowAsync(old)));
        Assert.Equal([number], PullRequests(await h.ShowAsync(next)));

        // A parent restarted after its child ended: the child is not run again, and is the new run's.
        forge.Commit(repo, "refs/heads/ff/steer-pr", new Dictionary<string, string?> { ["src/App.cs"] = "class App { } \n" });
        var parent = h.Start("m7steer:templates/steer_pr_parent", "--param", "wait_ms=4000", "--repo", Repo);
        await StartedAsync(h, parent, "hold");
        Assert.Equal(0, h.Cli("abort", parent).Exit);
        await EndsAsync(h, parent, "aborted");
        var restarted = await RestartAsync(h, parent, "hold");
        await EndsAsync(h, restarted, "completed");
        var view = await h.ShowAsync(restarted);
        Assert.Equal(["hold"], Harness.StartedSteps(view));
        Assert.Equal($"{parent}.kid.1", Assert.Single(view["children"]!.AsArray())!["run_id"]!.ToString());
        foreach (var id in new[] { old, next, parent, restarted })
            Assert.Empty(await h.WorkflowTaskFailuresAsync(id));
    }
}
