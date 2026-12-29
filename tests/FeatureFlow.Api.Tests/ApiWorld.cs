using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Temporalio.Api.Common.V1;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Converters;
using Temporalio.Exceptions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// A Temporal client that delivers nothing: every update the API sends is kept, with its arguments, and answered with
/// <see cref="Reply"/>. Its connection is lazy and used only when <see cref="Down"/>, so no Temporal server is needed.
/// </summary>
public sealed class FakeTemporal : IClientInterceptor
{
    public FakeTemporal() =>
        Client = new TemporalClient(TemporalConnection.CreateLazy(new TemporalConnectionOptions("127.0.0.1:1")), new TemporalClientOptions { Interceptors = [this] });

    public ITemporalClient Client { get; }

    public List<(string WorkflowId, string Update, object? Argument)> Updates { get; } = [];

    /// <summary>The runs the API started, each as the workflow's argument.</summary>
    public List<RunStart> Starts { get; } = [];

    /// <summary>Whether a start goes to the client's own connection, to which nothing answers, so it fails as it does when Temporal is down.</summary>
    public bool Down { get; set; }

    public string Reply { get; set; } = "recorded";

    /// <summary>The run's answer to the <c>steering</c> query, given the variants it was asked with; a test may throw as the client does.</summary>
    public Func<IReadOnlyList<string>, RunSteering> Steering { get; set; } = _ => throw new InvalidOperationException("the run was not to be asked");

    /// <summary>Awaited as each update is delivered, before it is answered, so a test can act while the API waits.</summary>
    public Func<Task>? Delivering { get; set; }

    public ClientOutboundInterceptor InterceptClient(ClientOutboundInterceptor nextInterceptor) => new Outbound(this, nextInterceptor);

    static readonly PropertyInfo KnownOutcome = typeof(WorkflowUpdateHandle).GetProperty("KnownOutcome", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

    sealed class Outbound(FakeTemporal fake, ClientOutboundInterceptor next) : ClientOutboundInterceptor(next)
    {
        public override async Task<WorkflowHandle<TWorkflow, TResult>> StartWorkflowAsync<TWorkflow, TResult>(StartWorkflowInput input)
        {
            if (fake.Down)
                return await base.StartWorkflowAsync<TWorkflow, TResult>(input);
            lock (fake.Starts)
            {
                if (fake.Starts.Any(s => s.RunId == input.Options.Id))
                    throw new WorkflowAlreadyStartedException("already started", input.Options.Id!, input.Workflow, "1");
                fake.Starts.Add((RunStart)input.Args.Single()!);
            }

            return new WorkflowHandle<TWorkflow, TResult>(fake.Client, input.Options.Id!);
        }

        public override Task<TResult> QueryWorkflowAsync<TResult>(QueryWorkflowInput input)
        {
            Assert.Equal(RunWorkflowNames.Steering, input.Query);
            return Task.FromResult((TResult)(object)fake.Steering((IReadOnlyList<string>)input.Args.Single()!));
        }

        public override async Task<WorkflowUpdateHandle<TResult>> StartWorkflowUpdateAsync<TResult>(StartWorkflowUpdateInput input)
        {
            lock (fake.Updates)
                fake.Updates.Add((input.Id, input.Update, input.Args.SingleOrDefault()));
            if (fake.Delivering is { } delivering)
                await delivering();
            var handle = new WorkflowUpdateHandle<TResult>(fake.Client, input.Options.Id ?? "update", input.Id, input.RunId);
            var payload = DataConverter.Default.PayloadConverter.ToPayload(new AnswerReply(fake.Reply));
            KnownOutcome.SetValue(handle, new Temporalio.Api.Update.V1.Outcome { Success = new Payloads { Payloads_ = { payload } } });
            return handle;
        }
    }
}

/// <summary>
/// An API over SQLite records and <see cref="FakeTemporal"/>, whose callers are named by test headers: <c>X-Person</c>,
/// <c>X-Roles</c> (comma separated) or <c>X-Groups</c>, and <c>X-Channel</c>. A body may claim anything; only the headers
/// stand for the authenticated identity.
/// </summary>
public sealed class ApiWorld : IAsyncDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ff-apiw-" + Guid.NewGuid().ToString("N"));
    readonly Microsoft.AspNetCore.Builder.WebApplication app;

    /// <summary>
    /// An API over <paramref name="records"/>, else a SQLite store of its own. A given store is shared: each test uses run
    /// ids of its own there. There is no code host unless <paramref name="codeHost"/> is given.
    /// </summary>
    public ApiWorld(OrganisationConfig? organisation = null, IReadOnlyList<IAuthenticator>? authenticators = null, ApiAuthConfig? auth = null,
        IRecordStoreProvider? records = null, ICodeHostProvider? codeHost = null)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "secrets.json"), """{ "api_token": "right" }""");
        Records = records ?? new SqliteRecordStore(Path.Combine(folder, "records.db"));
        var instances = new Dictionary<string, IReadOnlyDictionary<string, IProvider>>
        {
            ["record_store"] = new Dictionary<string, IProvider> { ["sqlite"] = Records },
            ["secrets"] = new Dictionary<string, IProvider> { ["file"] = new FileSecrets(Path.Combine(folder, "secrets.json")) },
            ["artifact_store"] = new Dictionary<string, IProvider> { ["files"] = new FileSystemArtifactStore(Path.Combine(folder, "artifacts")) },
            ["sandbox"] = new Dictionary<string, IProvider>
                { ["memory"] = new FeatureFlow.Providers.Testing.MemorySandbox(() => throw new InvalidOperationException("the API creates no sandbox")) { NetworkAccess = NetworkAccessModes.None } },
        };
        var defaults = new Dictionary<string, string> { ["record_store"] = "sqlite", ["secrets"] = "file", ["artifact_store"] = "files", ["sandbox"] = "memory" };
        if (codeHost is not null)
        {
            instances["code_host"] = new Dictionary<string, IProvider> { ["given"] = codeHost };
            defaults["code_host"] = "given";
        }

        var providers = new ProviderSet(instances, defaults, new Dictionary<string, string>());
        var installation = new InstallationConfig("localhost:7233", "default", "q", 5120, new Dictionary<string, ProviderTypeConfig>(),
            auth ?? new ApiAuthConfig("local_token", "secrets/api_token", "local", ["viewer", "approver", "steerer", "admin"]), 3, 10, Path.Combine(folder, "installation.yaml"));
        Organisation = (organisation ?? new OrganisationConfig("t", [], new PolicyConfig([], null, null, null, null), "")) with { Location = Path.Combine(folder, "organisation.yaml") };
        app = ApiApp.Build(new ApiServices(providers, installation, Organisation, Temporal.Client)
        {
            Authenticators = authenticators ?? [new HeaderAuthenticator()],
            PeopleRoles = new OrganisationRoles(Organisation),
            TranscriptReaders = Transcripts.Readers(FeatureFlow.Providers.Standard.StandardProviders.Factories),
            // The change feed polls only when a test says (ChangeFeed.PollAsync), and its heartbeat runs on Time.
            EventPoll = Timeout.InfiniteTimeSpan,
            Time = Time,
        }, "http://127.0.0.1:0");
        app.StartAsync().GetAwaiter().GetResult();
        Address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    public IRecordStoreProvider Records { get; }

    /// <summary>The change feed's clock: advance it to send the heartbeat.</summary>
    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; } = new();

    /// <summary>The API's change feed (<c>GET /events</c>): poll it to read the changes appended since.</summary>
    public ChangeFeed Feed => app.Services.GetRequiredService<ChangeFeed>();

    public FakeTemporal Temporal { get; } = new();

    public OrganisationConfig Organisation { get; }

    public Uri Address { get; }

    /// <summary>The API's services, such as its routes (<c>EndpointDataSource</c>).</summary>
    public IServiceProvider Services => app.Services;

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        TestFolders.Delete(folder);
    }

    sealed class HeaderAuthenticator : IAuthenticator
    {
        public Task<Caller?> AuthenticateAsync(HttpContext context, ApiServices services)
        {
            var person = context.Request.Headers["X-Person"].ToString();
            if (person.Length == 0)
                return Task.FromResult<Caller?>(null);
            static string[] List(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var groups = context.Request.Headers["X-Groups"].ToString();
            var channel = context.Request.Headers["X-Channel"].ToString();
            return Task.FromResult<Caller?>(new Caller(person, List(context.Request.Headers["X-Roles"].ToString()), groups.Length == 0 ? null : List(groups),
                channel.Length == 0 ? CallerChannels.Api : channel));
        }
    }

    /// <summary>A client acting as <paramref name="person"/> with <paramref name="roles"/>, or with identity-provider <paramref name="groups"/>.</summary>
    public HttpClient As(string person, string roles = "", string? groups = null, string? channel = null)
    {
        var http = new HttpClient { BaseAddress = Address };
        http.DefaultRequestHeaders.Add("X-Person", person);
        http.DefaultRequestHeaders.Add("X-Roles", roles);
        if (groups is not null)
            http.DefaultRequestHeaders.Add("X-Groups", groups);
        if (channel is not null)
            http.DefaultRequestHeaders.Add("X-Channel", channel);
        return http;
    }

    public static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient http, string path, string body)
    {
        using var response = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    public async Task RunAsync(string runId, params string[] repositories) =>
        await Records.AppendAsync(new RecordBatch([new RunRecord(runId, null, "std:templates/ticket_delivery", "running", "x", repositories, false, DateTimeOffset.UtcNow, null)]),
            TestContext.Current.CancellationToken);

    /// <summary>
    /// Locks the run to the standard library as it is in this repository, as <c>POST /runs</c> does; with
    /// <paramref name="appended"/> added to the end of its file <paramref name="path"/> where given.
    /// </summary>
    public async Task LockAsync(string runId, string? path = null, string appended = "")
    {
        var std = Library.Library.Open(Path.Combine(Repository.Root, "library", "std"), new DiagnosticBag())!;
        var pinned = LibraryLock.Pin(std);
        var files = new Dictionary<string, string>(pinned.Files);
        foreach (var (_, text) in std.Files.All)
            await StoreAsync(text);
        if (path is not null)
            files[path] = await StoreAsync(std.Files.All[path] + appended);
        var lockRef = await StoreAsync(JsonSerializer.Serialize(new LibraryLock([pinned with { Files = files }]), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        (await Records.AppendAsync(new RecordBatch(Locks: [new LockRecord(runId, lockRef, DateTimeOffset.UtcNow)]), TestContext.Current.CancellationToken)).Unwrap();
    }

    public async Task WaitAsync(string runId, string waitId, string kind, string type, IReadOnlyList<string>? reasonRequired = null) =>
        await Records.AppendAsync(new RecordBatch(Waits: [new WaitRecord(runId, waitId, kind, "implement", type, "reason", [], true, DateTimeOffset.UtcNow, ReasonRequired: reasonRequired)]),
            TestContext.Current.CancellationToken);

    public async Task<IReadOnlyList<T>> QueryAsync<T>(string query, string runId) =>
        (await Records.QueryAsync<T>(query, new Dictionary<string, string> { ["run_id"] = runId }, TestContext.Current.CancellationToken)).Unwrap();

    /// <summary>The text the API's artifact store holds under <paramref name="reference"/>.</summary>
    public async Task<string> ReadAsync(string reference)
    {
        await using var stream = (await new FileSystemArtifactStore(Path.Combine(folder, "artifacts")).GetAsync(new ArtifactRef(reference), TestContext.Current.CancellationToken)).Unwrap();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Stores <paramref name="text"/> in the API's artifact store; its reference.</summary>
    public async Task<string> StoreAsync(string text) =>
        (await new FileSystemArtifactStore(Path.Combine(folder, "artifacts")).PutAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), TestContext.Current.CancellationToken))
        .Unwrap().Id;

    public static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);
}
