using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// A session's endpoints authorise the authenticated caller (F8), whoever started the run: acting on a session needs a
/// role that may answer its decision, and is refused before anything is recorded or sent; a closed session takes nothing.
/// </summary>
public sealed class SessionApiTests : IAsyncDisposable
{
    const string Sid = "r1.gate-1";
    const string Commit = "0123456789abcdef0123456789abcdef01234567";

    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-api-session-" + Guid.NewGuid().ToString("N"));
    readonly List<Microsoft.AspNetCore.Builder.WebApplication> apps = [];
    readonly SqliteRecordStore records;
    readonly FileSystemArtifactStore artifacts;

    public SessionApiTests()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "secrets.json"), """{ "api_token": "right" }""");
        records = new SqliteRecordStore(Path.Combine(folder, "records.db"));
        artifacts = new FileSystemArtifactStore(Path.Combine(folder, "artifacts"));
    }

    /// <summary>A person other than the run's starter, by header, with <paramref name="roles"/>; the local token is the starter's.</summary>
    sealed class PersonAuthenticator(bool chat, params string[] roles) : IAuthenticator
    {
        public Task<Caller?> AuthenticateAsync(Microsoft.AspNetCore.Http.HttpContext context, ApiServices services) =>
            Task.FromResult(context.Request.Headers["X-Test-Person"].ToString() is { Length: > 0 } person
                ? new Caller(person, roles, null, chat ? CallerChannels.Chat : CallerChannels.Api)
                : null);
    }

    HttpClient Start(params string[] personRoles) => Start(["approver"], false, personRoles);

    /// <summary>An API whose approval rule for the session's decision type needs <paramref name="ruleRoles"/>; <paramref name="chat"/> callers come through chat.</summary>
    HttpClient Start(string[] ruleRoles, bool chat, params string[] personRoles)
    {
        var providers = new ProviderSet(
            new Dictionary<string, IReadOnlyDictionary<string, IProvider>>
            {
                ["record_store"] = new Dictionary<string, IProvider> { ["sqlite"] = records },
                ["secrets"] = new Dictionary<string, IProvider> { ["file"] = new FileSecrets(Path.Combine(folder, "secrets.json")) },
                ["artifact_store"] = new Dictionary<string, IProvider> { ["files"] = artifacts },
            },
            new Dictionary<string, string> { ["record_store"] = "sqlite", ["secrets"] = "file", ["artifact_store"] = "files" },
            new Dictionary<string, string>());
        var installation = new InstallationConfig("localhost:7233", "default", "q", 5120, new Dictionary<string, ProviderTypeConfig>(),
            new ApiAuthConfig("local_token", "secrets/api_token", "starter", ["steerer", "approver"]), 3, 10, Path.Combine(folder, "installation.yaml"));
        var organisation = new OrganisationConfig("t", [],
            new PolicyConfig([new ApprovalRule("project.requirements_session", ruleRoles, 1, false, new Cap<bool>(false, false))], null, null, null, null),
            Path.Combine(folder, "organisation.yaml"));
        var app = ApiApp.Build(new ApiServices(providers, installation, organisation, null!)
            { Authenticators = [new PersonAuthenticator(chat, personRoles), new LocalTokenAuthenticator()] }, "http://127.0.0.1:0");
        app.StartAsync().GetAwaiter().GetResult();
        apps.Add(app);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "right");
        http.DefaultRequestHeaders.Add("X-Test-Person", "pat");
        return http;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var app in apps)
            await app.DisposeAsync();
        Directory.Delete(folder, recursive: true);
    }

    async Task OpenSessionAsync(bool open = true, bool document = false)
    {
        var now = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        await records.AppendAsync(new RecordBatch(
            [new RunRecord("r1", null, "std:templates/project_delivery", "running", "starter", ["acme/api"], false, now, null)],
            [new WaitRecord("r1", "gate-1", open ? "gate" : "", "define", open ? "project.requirements_session" : "", "gate", ["submitted", "abandoned"], open, now,
                ReasonRequired: ["abandoned"])],
            Sessions: [new SessionRecord(Sid, "r1", "gate-1", "define", "", "acme/api", "ff/session/r1/gate-1", Commit, SessionStatuses.Prepared, null, null, now)]),
            ct);
        if (!document)
            return;
        // The workspace document the session opened with, which names the outcome that abandons it.
        var text = JsonSerializer.Serialize(new SessionDocument(Sid, "r1", "gate-1", "define", "acme/api", "ff/session/r1/gate-1",
            Commit, "", [], "", new Dictionary<string, string>(), [], "submitted", "abandoned", ""), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var stored = (await artifacts.PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), ct)).Unwrap();
        await records.AppendAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(SessionNames.EventKey(Sid), SessionNames.WorkspaceEvent, "the workspace", now, new() { Reference = stored.Id })]), ct);
    }

    async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient http, string path, string body)
    {
        using var response = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    async Task<IReadOnlyList<AnswerRecord>> AnswersAsync() =>
        (await records.QueryAsync<AnswerRecord>(Queries.Answers, new Dictionary<string, string> { ["run_id"] = "r1" }, TestContext.Current.CancellationToken)).Unwrap();

    [Fact]
    public async Task A_session_names_the_command_that_opens_it_locally_in_its_list_and_when_fetched()
    {
        var http = Start("viewer");
        await OpenSessionAsync(document: true);
        var ct = TestContext.Current.CancellationToken;

        var list = JsonNode.Parse(await http.GetStringAsync("runs/r1/sessions", ct))!;
        var detail = JsonNode.Parse(await http.GetStringAsync($"sessions/{Sid}", ct))!;

        const string expected = $"ff session fetch {Sid} --out .ff-session";
        Assert.Equal(expected, list["sessions"]![0]!["open_command"]!.GetValue<string>());
        Assert.Equal(expected, detail["session"]!["open_command"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_person_without_a_role_that_may_answer_the_decision_may_read_the_session_but_not_act_on_it()
    {
        var http = Start("viewer");
        await OpenSessionAsync();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("runs/r1/sessions", TestContext.Current.CancellationToken)).StatusCode);
        foreach (var (path, body) in new[]
                 {
                     ($"sessions/{Sid}/submit", $$"""{ "revision": "{{Commit}}" }"""),
                     ($"sessions/{Sid}/checks", $$"""{ "step": "check_requirements", "revision": "{{Commit}}" }"""),
                     ($"sessions/{Sid}/abandon", """{ "reason": "not needed" }"""),
                 })
        {
            var (status, text) = await PostAsync(http, path, body);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("pat may not answer project.requirements_", text);
        }

        Assert.Empty(await AnswersAsync());
    }

    [Theory]
    [InlineData("approver", false, HttpStatusCode.Forbidden)]
    [InlineData("lead", true, HttpStatusCode.Forbidden)]
    [InlineData("lead", false, HttpStatusCode.Conflict)]
    public async Task The_approval_rule_for_the_decision_type_decides_who_may_submit(string personRole, bool chat, HttpStatusCode expected)
    {
        // The rule needs lead, which the person holds or not; from_chat is false. Authorised, the submission goes on and is
        // refused only because this test's session has no workspace (409).
        var http = Start(["lead"], chat, "viewer", personRole);
        await OpenSessionAsync();

        var (status, text) = await PostAsync(http, $"sessions/{Sid}/submit", $$"""{ "revision": "{{Commit}}" }""");

        Assert.True(expected == status, text);
        if (expected == HttpStatusCode.Forbidden)
            Assert.Contains(chat ? "may not be answered from chat" : "approval:", text);
        Assert.Empty(await AnswersAsync());
    }

    [Fact]
    public async Task A_submission_or_check_names_a_full_commit_and_a_closed_session_takes_nothing()
    {
        var http = Start("approver");
        await OpenSessionAsync(open: false);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(http, $"sessions/{Sid}/submit", """{ "revision": "main" }""")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(http, $"sessions/{Sid}/checks", """{ "step": "check_requirements", "revision": "HEAD" }""")).Status);
        var (status, text) = await PostAsync(http, $"sessions/{Sid}/submit", $$"""{ "revision": "{{Commit}}" }""");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("no longer open", text);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(http, "sessions/r1.gate-9/submit", $$"""{ "revision": "{{Commit}}" }""")).Status);
        Assert.Empty(await AnswersAsync());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "reason": "" }""")]
    public async Task Abandoning_a_session_without_a_reason_is_refused_and_nothing_is_recorded(string body)
    {
        // Abandoning answers with the decision's abandon outcome, a failure (std: abandoned), which needs a reason (LOG 502).
        var http = Start("approver");
        await OpenSessionAsync(document: true);

        var (status, text) = await PostAsync(http, $"sessions/{Sid}/abandon", body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("reason is required", text);
        Assert.Empty(await AnswersAsync());
    }

    [Fact]
    public async Task A_submission_or_abandonment_with_a_reason_over_four_kilobytes_is_refused()
    {
        var http = Start("approver");
        await OpenSessionAsync();
        var tooLong = new string('x', 4097);

        var submit = await PostAsync(http, $"sessions/{Sid}/submit", $$"""{ "revision": "{{Commit}}", "reason": "{{tooLong}}" }""");
        var abandon = await PostAsync(http, $"sessions/{Sid}/abandon", $$"""{ "reason": "{{tooLong}}" }""");

        Assert.All(new[] { submit, abandon }, r => Assert.Equal((HttpStatusCode.BadRequest, true), (r.Status, r.Body.Contains("at most 4096 bytes", StringComparison.Ordinal))));
        Assert.Empty(await AnswersAsync());
    }

    [Fact]
    public async Task A_check_shows_what_the_run_said_of_its_end()
    {
        var http = Start("viewer");
        await OpenSessionAsync();
        SessionCheckRecord Check(string id, string status, string? detail) => new(Sid, id, "check_requirements", Commit, "digest", status, null, DateTimeOffset.UtcNow, detail);
        await records.AppendAsync(new RecordBatch(SessionChecks: [Check("check-1", "failed", "the files cannot be imported"), Check("check-2", "running", null)]),
            TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(await http.GetStringAsync($"sessions/{Sid}/checks", TestContext.Current.CancellationToken));

        Assert.Equal(["the files cannot be imported", null], body.RootElement.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("detail").GetString()));
    }
}
