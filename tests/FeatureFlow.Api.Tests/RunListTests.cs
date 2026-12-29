using System.Net;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// How <c>GET /runs</c> reads: every active run tree and a page of the finished ones, each tree whole, less the runs the caller
/// does not view; and that neither it nor a run's findings make more record queries as the runs or the findings grow in number.
/// </summary>
public sealed class RunListTests : IAsyncDisposable
{
    static readonly string[] Api = ["acme/api"];
    static readonly DateTimeOffset T0 = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

    readonly ReadsWorld world = new();

    public ValueTask DisposeAsync() => world.DisposeAsync();

    static RunRecord Finished(string id, int minute, string? parent = null, string repository = "acme/api") =>
        new(id, parent, "std:templates/ticket_delivery", "completed", "x", [repository], false, T0.AddMinutes(minute), null);

    static PullRequestRecord PullRequest(string run) =>
        new(run, "acme/api", 7, "deliver.open_pr", new PullRequestState(new PullRequestRef(new RepoRef("acme/api"), 7), "open", "Title", "", "ff/t", "abc", "main", false, true,
            [], [], null, null, "https://github.com/acme/api/pull/7", 1, 1, 1, "clean"), [], new CheckStatus("abc", []), T0);

    /// <summary>
    /// A project tree whose ticket runs a step and has two waits, one of a type the organisation has no rule for, so the run's
    /// locked libraries say who may answer; and a finished run. Each run has a pull request.
    /// </summary>
    async Task AddAsync(int n)
    {
        var tree = await world.ProjectAsync(epics: 1, tickets: 1);
        var ticket = tree.Tickets[0];
        await world.AppendAsync(new RecordBatch([Finished($"done-{n}", n)],
            [
                new WaitRecord(ticket, "gate-1", "gate", "approve_spec", "ticket.spec_approval", "Approve?", ["approved"], true, T0),
                new WaitRecord(ticket, "gate-2", "gate", "verify.fix.person", "findings.triage", "Triage", ["triaged"], true, T0),
            ],
            [new TimelineRecord(ticket, 1, "started", "implement", null, T0)],
            PullRequests: [PullRequest(tree.Project), PullRequest(ticket), PullRequest($"done-{n}")]));
    }

    [Fact]
    public async Task The_list_makes_the_same_queries_for_few_runs_and_for_many()
    {
        RunList list = null!;
        Task ListAsync() => Task.Run(async () => list = await world.GetAsync<RunList>("runs"));
        await AddAsync(1);
        var few = await world.Counting.DuringAsync(ListAsync);
        Assert.Equal(4, list.Runs.Count);
        for (var n = 2; n <= 6; n++)
            await AddAsync(n);

        var many = await world.Counting.DuringAsync(ListAsync);

        Assert.Equal(24, list.Runs.Count);
        // Every tree was read in full, so the equal count is not of a list that left something out.
        var roots = list.Runs.Where(r => r.Level == "project").ToList();
        Assert.Equal(6, roots.Count);
        Assert.All(roots, r => Assert.Equal((3, 2, 1), (r.CurrentSteps!.Count, r.NeedsYou, r.Running)));
        Assert.All(list.Runs.Where(r => r.Level != "epic"), r => Assert.Single(r.PullRequests!));
        Assert.Equal(few, many);
    }

    [Theory]
    [InlineData("findings")]
    [InlineData("findings/F-1")]
    [InlineData("review")]
    [InlineData("steps/verify.fix.person")]
    [InlineData("")]
    public async Task Finding_histories_are_read_together(string route)
    {
        var tree = await world.ProjectAsync(epics: 1, tickets: 1);
        var ticket = tree.Tickets[0];
        Task FindingAsync(int n) => world.AppendAsync(new RecordBatch(
            Findings: [new FindingRecord(ticket, $"F-{n}", $"fp-{n}", new ReportedFinding("rule", $"Title {n}", "d", "high", true, FindingBases.Reasoned, new FindingLocation("acme/api", "A.cs")),
                "review", "a-model", FindingStates.Escalated, "h1", "h1", 1, 0, 0, false, T0)],
            FindingEvents: [new FindingEventRecord(ticket, $"F-{n}", $"k{n}", FindingEventKinds.Raised, FindingStates.Open, "review", null, "verify.fix.person", "h1", null, T0)]));
        // The run's page titles the triage wait with how many findings need a person.
        await world.AppendAsync(new RecordBatch(Waits: [new WaitRecord(ticket, "gate-2", "gate", "verify.fix.person", "findings.triage", "Triage", ["triaged"], true, T0)],
            Timeline: [new TimelineRecord(ticket, 1, "started", "verify.fix.person", null, T0)]));
        Task ReadAsync() => world.Http.GetStringAsync($"runs/{ticket}/{route}".TrimEnd('/'), TestContext.Current.CancellationToken);
        await FindingAsync(1);
        var few = await world.Counting.DuringAsync(ReadAsync);
        for (var n = 2; n <= 6; n++)
            await FindingAsync(n);

        Assert.Equal(few, await world.Counting.DuringAsync(ReadAsync));
    }

    [Fact]
    public async Task Finished_trees_come_a_page_at_a_time_most_recently_updated_first_each_whole()
    {
        await world.AppendAsync(new RecordBatch(
        [
            // The oldest of all, and still running: it is on the first page whatever has finished since.
            new RunRecord("active", null, "std:templates/ticket_delivery", "running", "x", Api, false, T0.AddDays(-9), null),
            Finished("active.child", -20_000, "active"),
            .. Enumerable.Range(1, 60).SelectMany(n => new[] { Finished($"root-{n}", n), Finished($"root-{n}.child", -n, $"root-{n}") }),
        ]));

        var first = await world.GetAsync<RunList>("runs");
        var second = await world.GetAsync<RunList>("runs?page=2");
        var third = await world.GetAsync<RunList>("runs?page=3");

        static IEnumerable<string> Trees(IEnumerable<int> roots) => roots.SelectMany(n => new[] { $"root-{n}", $"root-{n}.child" });
        static IEnumerable<string> Roots(RunList list) => list.Runs.Where(r => r.ParentRunId is null).Select(r => r.RunId);
        Assert.Equal(["active", .. Enumerable.Range(11, 50).Reverse().Select(n => $"root-{n}")], Roots(first));
        Assert.Equal(Trees(Enumerable.Range(11, 50)).Concat(["active", "active.child"]).Order(), first.Runs.Select(r => r.RunId).Order());
        Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(n => $"root-{n}"), Roots(second));
        Assert.Equal(Trees(Enumerable.Range(1, 10)).Order(), second.Runs.Select(r => r.RunId).Order());
        Assert.Empty(third.Runs);
        Assert.Equal((true, false, false), (first.More, second.More, third.More));
    }

    /// <summary>A run is listed by its own scope: a finished child of a run the caller does not view is listed, its parent is not, and a page may be short.</summary>
    [Fact]
    public async Task Every_page_leaves_out_the_runs_the_caller_does_not_view()
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([], null, null, null, null), "")
        {
            Teams = new Dictionary<string, TeamConfig>
            {
                ["payments"] = new("payments", ["acme/payments-*"], [], new Dictionary<string, PeopleRoleConfig> { ["viewer"] = new(["payments"]) }),
            },
        };
        await using var teams = new ApiWorld(organisation);
        (await teams.Records.AppendAsync(new RecordBatch(
        [
            .. Enumerable.Range(1, 60).Select(n => Finished($"web-{n}", n, repository: n is 5 or 55 ? "acme/payments-api" : "acme/web")),
            Finished("web-20.child", 0, "web-20", "acme/payments-api"),
            new RunRecord("web-active", null, "std:templates/ticket_delivery", "running", "x", ["acme/web"], false, T0, null),
        ]), TestContext.Current.CancellationToken)).Unwrap();
        using var pia = teams.As("pia", groups: "payments");
        async Task<RunList> PageAsync(int page) =>
            JsonSerializer.Deserialize<RunList>(await pia.GetStringAsync($"runs?page={page}", TestContext.Current.CancellationToken), ApiJson.Options)!;

        Assert.Equal(["web-55", "web-20.child"], (await PageAsync(1)).Runs.Select(r => r.RunId));
        Assert.Equal(["web-5"], (await PageAsync(2)).Runs.Select(r => r.RunId));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("99999999999")]
    [InlineData("two")]
    public async Task A_page_that_is_not_one_is_refused(string page)
    {
        using var response = await world.Http.GetAsync($"runs?page={page}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
