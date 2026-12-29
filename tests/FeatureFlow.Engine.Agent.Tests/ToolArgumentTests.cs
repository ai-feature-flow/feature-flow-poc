using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using FeatureFlow.SandboxClient;

namespace FeatureFlow.Engine.Agent.Tests;

/// <summary>
/// An engine tool called with an argument of the wrong type, through the sandbox client and the endpoint as an agent's call
/// goes: the agent is told which argument was wrong, its session goes on, and a corrected call works. <c>checkpoint</c>
/// never reaches the endpoint, so its test is with the sandbox client's.
/// </summary>
public sealed class ToolArgumentTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), $"ff-arguments-{Guid.NewGuid():N}");
    readonly SqliteRecordStore store;
    readonly Signals signals = new();
    readonly AgentEndpointServices services;
    static readonly StepClaims Claims = new("run-1/implement/1", "run-1", "run-1", "implement", "branch", ["read", "shell"], 0, "claude");
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A run that takes any question, plan query and proposal.</summary>
    sealed class Signals : IRunSignals
    {
        public List<QuestionSignal> Questions { get; } = [];

        public Func<QuestionSignal, Task> Answer { get; set; } = _ => Task.CompletedTask;

        public Task QuestionOpenedAsync(string workflowId, QuestionSignal question, CancellationToken cancellationToken)
        {
            Questions.Add(question);
            return Answer(question);
        }

        public Task ModelUnreachableAsync(string workflowId, ModelUnreachableSignal signal, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AgentPlanView> PlanAsync(string workflowId, AgentPlanQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentPlanView(AgentPlanView.Ok, null, null, "run-1", "ticket", 4, null, null, "readable", [], []));

        public Task<PatchPreview> PreviewAsync(string workflowId, PatchPreviewQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new PatchPreview(PatchPreview.Applies, [], [], 4, null));

        public Task<PatchPreview> ChildPreviewAsync(string workflowId, ChildPatchPreviewQuery query, CancellationToken cancellationToken) => throw new NotImplementedException();
    }

    public ToolArgumentTests()
    {
        Directory.CreateDirectory(folder);
        store = new SqliteRecordStore(Path.Combine(folder, "records.db"));
        services = new AgentEndpointServices(StepTokens.FromSecret("k"), store, signals, new Dictionary<string, ModelProxy>(), _ => null, TimeSpan.FromMilliseconds(20));
        store.AppendAsync(new RecordBatch(AgentSteps:
        [
            new AgentStepRecord(Claims.StepKey, "run-1", "run-1", "implement", "ticket", ReportAndHookTests.Contract, new AgentStepLimits(2, 2, TimeSpan.FromHours(1)), DateTimeOffset.UtcNow),
        ]), CancellationToken.None).GetAwaiter().GetResult().Unwrap();
    }

    public void Dispose() => TestFolders.Delete(folder);

    /// <summary>The text each call gives the agent, or null for a call that ended the session.</summary>
    async Task<string?[]> CallAsync(string tool, params string[] arguments)
    {
        await using var app = AgentEndpoint.Build(services, "http://127.0.0.1:0");
        await app.StartAsync(Ct);
        var token = services.Tokens.Issue(Claims with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
        var engine = new EngineClient([app.Urls.First()], token, TimeSpan.FromSeconds(0.3), new ClientLog(null)) { Pause = TimeSpan.FromMilliseconds(10) };
        var texts = new List<string?>();
        foreach (var given in arguments)
        {
            var server = new McpServer(engine, new McpSettings(folder, null, Questions: true, Checkpoint: false, Planning: true), new ClientLog(null), () => { });
            var call = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonNode.Parse(given) },
            };
            var output = new StringWriter();
            await server.RunAsync(new StringReader(call.ToJsonString() + "\n"), output, Ct);
            texts.Add(output.ToString() is { Length: > 0 } reply ? JsonNode.Parse(reply)!["result"]!["content"]![0]!["text"]!.ToString() : null);
        }

        return [.. texts];
    }

    [Theory]
    [InlineData("""{"question":5}""", "question must be text")]
    [InlineData("""{"question":{"text":"Which?"}}""", "question must be text")]
    [InlineData("""{"options":["a"]}""", "question must be text")]
    [InlineData("""{"question":"Which?","context":{"file":"a.cs"}}""", "context must be text")]
    [InlineData("""{"question":"Which?","options":[1,2]}""", "options must be a list of texts")]
    [InlineData("""{"question":"Which?","options":"a or b"}""", "options must be a list of texts")]
    public async Task A_wrongly_typed_question_is_asked_of_nobody_and_the_corrected_one_is(string wrong, string told)
    {
        signals.Answer = async q => (await store.AppendAsync(new RecordBatch(Questions:
            [new QuestionRecord(Claims.StepKey, "run-1", q.QuestionId, q.Text, [], QuestionRecord.Answered, "teal", DateTimeOffset.UtcNow)]), Ct)).Unwrap();

        var texts = await CallAsync("ask_human", wrong, """{"question":"Which?","options":["a","b"],"context":"The tests need one."}""");

        Assert.Contains(told, texts[0], StringComparison.Ordinal);
        Assert.Equal("The person answered: teal", texts[1]);
        Assert.Single(signals.Questions);
    }

    /// <summary>A client error, so the sandbox client takes it as an answer and does not retry it as an outage.</summary>
    [Fact]
    public async Task A_wrongly_typed_question_is_answered_400()
    {
        await using var app = AgentEndpoint.Build(services, "http://127.0.0.1:0");
        await app.StartAsync(Ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            services.Tokens.Issue(Claims with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() }));

        var response = await client.PostAsync("/agent/v1/questions", new StringContent("""{"questionId":"q-1","question":5}"""), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("""{"target":5}""")]
    [InlineData("""{"target":{"plan":"self"}}""")]
    [InlineData("""{"target":"child"}""")]
    public async Task A_wrong_plan_target_is_named_and_the_corrected_one_is_read(string wrong)
    {
        var texts = await CallAsync("inspect_plan", wrong, """{"target":"self"}""");

        Assert.Contains("target must be self or parent", texts[0], StringComparison.Ordinal);
        Assert.Equal(4, JsonNode.Parse(texts[1]!)!["revision"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("target", "5")]
    [InlineData("base_revision", "{}")]
    [InlineData("base_revision", "null")]
    [InlineData("resume_at", "5")]
    [InlineData("reason", "{}")]
    [InlineData("changes", "\"none\"")]
    [InlineData("changes", "[5]")]
    [InlineData("changes", "[null]")]
    [InlineData("withdraw", "\"no\"")]
    public async Task A_wrongly_typed_proposal_is_refused_naming_the_argument_and_the_corrected_one_is_staged(string argument, string value)
    {
        const string proposal = """
            {"target":"self","base_revision":4,"resume_at":"migrate","reason":"the schema needs a migration",
             "changes":[{"op":"insert","after":"implement","step":{"id":"migrate","agent":{"role":"std:roles/implementer"}}}]}
            """;
        var wrong = JsonNode.Parse(proposal)!;
        wrong[argument] = JsonNode.Parse(value);

        var texts = await CallAsync("propose_patch", wrong.ToJsonString(), proposal);

        Assert.Contains(argument == "changes" && value[0] == '[' ? "a patch change" : argument, texts[0], StringComparison.Ordinal);
        Assert.StartsWith("Staged", texts[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("outcome", "5", "outcome")]
    [InlineData("summary", "5", "summary must be text")]
    [InlineData("outputs", "[5]", "outputs must be an object")]
    [InlineData("outputs", """{"answer":"x","count":{"n":[null,1.5]}}""", "output 'count'")]
    [InlineData("artifacts", "5", "artifacts must be an object")]
    [InlineData("artifacts", "[5]", "artifact 'notes'")]
    [InlineData("artifacts", """{"notes":5}""", "artifact 'notes' must be given as a path")]
    public async Task A_wrongly_typed_report_is_rejected_naming_the_argument_and_the_corrected_one_is_accepted(string argument, string value, string told)
    {
        const string report = """{"outcome":"implemented","summary":"done","outputs":{"answer":"x","count":1},"artifacts":{"notes":"notes.md"}}""";
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.md"), "x", Ct);
        var wrong = JsonNode.Parse(report)!;
        wrong[argument] = JsonNode.Parse(value);

        var texts = await CallAsync("report", wrong.ToJsonString(), report);

        Assert.Contains(told, texts[0], StringComparison.Ordinal);
        Assert.StartsWith("Report accepted", texts[1], StringComparison.Ordinal);
    }
}
