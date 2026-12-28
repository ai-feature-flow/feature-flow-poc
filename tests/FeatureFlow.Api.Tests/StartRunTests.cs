using System.Net;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// <c>POST /runs</c> holds a start to check 18 before the run exists (LOG 495): a required parameter missing, or a literal
/// of the wrong type, is refused with 400 naming each, and nothing is started. So is one over more repositories than its
/// template delivers (check 38). It also settles the run's tracker issue (LOG 501).
/// </summary>
public sealed class StartRunTests : IAsyncDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ff-start-" + Guid.NewGuid().ToString("N"));
    readonly ApiWorld world;

    public StartRunTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "templates"));
        File.WriteAllText(Path.Combine(root, "library.yaml"), "name: probe\nversion: 0.1.0\nentrypoints:\n  - { template: needs }\n  - { template: tracked }\n  - { template: one }\n");
        File.WriteAllText(Path.Combine(root, "templates", "one.yaml"), """
            api_version: feature-flow/v1
            kind: template
            metadata: { name: one, level: ticket, multi_repository_template: probe:templates/tracked }
            steps:
              - id: comment
                action: tracker.update
                with: { op: comment, issue: ACME-1, body: started }
                routes:
                  done: { end: completed }
            """);
        File.WriteAllText(Path.Combine(root, "templates", "tracked.yaml"), """
            api_version: feature-flow/v1
            kind: template
            metadata: { name: tracked, level: ticket, tracker_parameter: ticket_id }
            parameters:
              ticket_id: { type: string, required: true }
            steps:
              - id: comment
                action: tracker.update
                with: { op: comment, issue: "${params.ticket_id}", body: started }
                routes:
                  done: { end: completed }
            """);
        File.WriteAllText(Path.Combine(root, "templates", "needs.yaml"), """
            api_version: feature-flow/v1
            kind: template
            metadata: { name: needs, level: ticket }
            parameters:
              ticket_id: { type: string, required: true }
              attempts: { type: number, required: true }
              branch: { type: string, default: main }
            steps:
              - id: comment
                action: tracker.update
                with: { op: comment, issue: "${params.ticket_id}", body: started }
                routes:
                  done: { end: completed }
            """);
        world = new ApiWorld(new OrganisationConfig("t", [new LibrarySourceConfig("probe", "directory", root)], new PolicyConfig([], null, null, null, null), ""));
    }

    public async ValueTask DisposeAsync()
    {
        await world.DisposeAsync();
        Directory.Delete(root, recursive: true);
    }

    async Task<(HttpStatusCode Status, string Body)> StartAsync(string parameters, string template = "needs", string trackerIssue = "")
    {
        var issue = trackerIssue.Length == 0 ? "" : $$""", "tracker_issue": "{{trackerIssue}}" """;
        var (status, body) = await ApiWorld.PostAsync(world.As("eve", "steerer"), "runs", $$"""{ "template": "probe:templates/{{template}}", "parameters": {{parameters}}{{issue}} }""");
        return (status, status == HttpStatusCode.BadRequest ? JsonSerializer.Deserialize<ErrorResponse>(body, ApiJson.Options)!.Error : body);
    }

    [Fact]
    public async Task A_template_that_names_its_tracker_parameter_takes_the_runs_tracker_issue_from_it()
    {
        // LOG 501: one source for the ticket. The same key given twice is accepted; another is refused naming both.
        var (derived, derivedBody) = await StartAsync("""{ "ticket_id": "\"ACME-1\"" }""", "tracked");
        var (same, sameBody) = await StartAsync("""{ "ticket_id": "\"ACME-2\"" }""", "tracked", "ACME-2");
        var (other, otherBody) = await StartAsync("""{ "ticket_id": "\"ACME-3\"" }""", "tracked", "ACME-4");

        Assert.True((derived, same) == (HttpStatusCode.Created, HttpStatusCode.Created), derivedBody + sameBody);
        Assert.Equal(["ACME-1", "ACME-2"], world.Temporal.Starts.Select(s => s.TrackerIssue));
        Assert.Equal(HttpStatusCode.BadRequest, other);
        Assert.Equal("tracker_issue 'ACME-4' is not parameter ticket_id 'ACME-3', which is this template's tracker issue; give only ticket_id", otherBody);
    }

    [Fact]
    public async Task A_template_that_names_no_tracker_parameter_takes_the_requested_tracker_issue()
    {
        var (status, body) = await StartAsync("""{ "ticket_id": "\"ACME-1\"", "attempts": "3" }""", trackerIssue: "ACME-9");

        Assert.True(status == HttpStatusCode.Created, body);
        Assert.Equal("ACME-9", Assert.Single(world.Temporal.Starts).TrackerIssue);
    }

    [Fact]
    public async Task A_start_missing_required_parameters_is_refused_naming_each()
    {
        var (status, body) = await StartAsync("{}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("required parameter 'ticket_id' is not bound", body, StringComparison.Ordinal);
        Assert.Contains("required parameter 'attempts' is not bound", body, StringComparison.Ordinal);
        Assert.DoesNotContain("branch", body, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Starts);
    }

    [Fact]
    public async Task A_start_over_several_repositories_is_refused_when_the_template_delivers_one()
    {
        var (refused, refusal) = await PostAsync("""["acme/api", "acme/web"]""");
        var (one, oneBody) = await PostAsync("""["acme/api"]""");

        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Contains("probe:templates/one delivers one repository, but the run has 2 (acme/api, acme/web); use probe:templates/tracked for several", refusal, StringComparison.Ordinal);
        Assert.True(one == HttpStatusCode.Created, oneBody);
        Assert.Equal(["acme/api"], Assert.Single(world.Temporal.Starts).Repositories);

        Task<(HttpStatusCode, string)> PostAsync(string repositories) =>
            ApiWorld.PostAsync(world.As("eve", "steerer"), "runs", $$"""{ "template": "probe:templates/one", "repositories": {{repositories}} }""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_start_on_an_unprotected_repository_asks_the_person_first_unless_there_is_nothing_to_accept(bool required)
    {
        var forge = new InMemoryForge();
        forge.CreateRepository("acme/api", null);
        forge.Protect(forge.CreateRepository("acme/web", null), new BranchProtection("main", true, true, 1, []));
        await using var guarded = new ApiWorld(world.Organisation with { Policy = world.Organisation.Policy with { RequireProtection = required } }, codeHost: new InMemoryCodeHost(forge));
        Task<(HttpStatusCode, string)> PostAsync(string repository, string more = "") =>
            ApiWorld.PostAsync(guarded.As("eve", "steerer"), "runs", $$"""{ "template": "probe:templates/one", "repositories": ["{{repository}}"]{{more}} }""");

        var (asked, warning) = await PostAsync("acme/api");
        if (required)
        {
            // The run's own check refuses it, accepted or not: the API does not offer what the organisation does not allow.
            Assert.True(asked == HttpStatusCode.Created, warning);
            return;
        }

        Assert.Equal(HttpStatusCode.Conflict, asked);
        Assert.StartsWith("acme/api's default branch main has no branch protection", JsonSerializer.Deserialize<ErrorResponse>(warning, ApiJson.Options)!.Error, StringComparison.Ordinal);
        Assert.Empty(guarded.Temporal.Starts);

        var (accepted, acceptedBody) = await PostAsync("acme/api", ", \"accept_unprotected\": true");
        var (plain, plainBody) = await PostAsync("acme/web");
        var (unread, unreadBody) = await PostAsync("acme/unknown");         // the run's own check says why it cannot be read

        Assert.True((accepted, plain, unread) == (HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created), acceptedBody + plainBody + unreadBody);
        Assert.Equal(["acme/api"], guarded.Temporal.Starts[0].AcceptedUnprotected);
        Assert.Equal("eve", guarded.Temporal.Starts[0].Requester);
        Assert.All(guarded.Temporal.Starts.Skip(1), s => Assert.Null(s.AcceptedUnprotected));
    }

    [Fact]
    public async Task A_literal_of_the_wrong_type_is_refused()
    {
        var (status, body) = await StartAsync("""{ "ticket_id": "\"ACME-1\"", "attempts": "\"three\"" }""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("parameter 'attempts' (number)", body, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Starts);
    }

    [Fact]
    public async Task A_start_with_every_required_parameter_is_accepted()
    {
        var (status, body) = await StartAsync("""{ "ticket_id": "\"ACME-1\"", "attempts": "3" }""");

        Assert.True(status == HttpStatusCode.Created, body);
        var start = Assert.Single(world.Temporal.Starts);
        Assert.Equal(("probe:templates/needs", "\"ACME-1\"", "3"), (start.Template, start.Parameters["ticket_id"], start.Parameters["attempts"]));
    }

    [Fact]
    public async Task A_start_Temporal_does_not_take_leaves_a_failed_run_and_tells_the_caller_why()
    {
        world.Temporal.Down = true;

        var (status, body) = await StartAsync("""{ "ticket_id": "\"ACME-1\"", "attempts": "3" }""");

        var run = Assert.Single((await world.Records.QueryAsync<RunRecord>(Queries.Runs, new Dictionary<string, string>(), TestContext.Current.CancellationToken)).Unwrap());
        Assert.Equal("failed", run.Status);
        Assert.StartsWith("the run could not be started: ", run.Detail, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:1", run.Detail, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal($"run {run.RunId} failed: {run.Detail}", JsonSerializer.Deserialize<ErrorResponse>(body, ApiJson.Options)!.Error);

        // Should Temporal have taken the start after all, what the run records itself wins.
        await world.Records.AppendAsync(new RecordBatch([run with { Status = "running", Detail = null, UpdatedAt = run.UpdatedAt.AddMilliseconds(1) }]), TestContext.Current.CancellationToken);
        Assert.Equal("running", Assert.Single(await world.QueryAsync<RunRecord>(Queries.Run, run.RunId)).Status);
    }
}
