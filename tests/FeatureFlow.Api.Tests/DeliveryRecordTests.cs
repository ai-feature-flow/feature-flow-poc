using System.Net;
using System.Text;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Local;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// An override, an answer and an abort take effect only with a record of them: nothing is delivered when the first record
/// cannot be written, and the record of the result does not depend on the caller still being connected.
/// </summary>
public sealed class DeliveryRecordTests
{
    const string Run = "r1";

    public static TheoryData<string, string> Deliveries => new()
    {
        { $"runs/{Run}/overrides", """{ "key": "skip", "step_id": "implement", "reason": "not needed" }""" },
        { $"runs/{Run}/answers", """{ "wait_id": "w1", "outcome": "approved", "reason": "looks right" }""" },
        { $"runs/{Run}/abort", """{ "reason": "stop" }""" },
    };

    [Theory]
    [MemberData(nameof(Deliveries))]
    public async Task Nothing_is_delivered_when_the_first_record_cannot_be_written(string path, string body)
    {
        await using var records = new FlakyRecords();
        await using var world = await WorldAsync(records);
        records.Failing = _ => true;

        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin,approver"), path, body);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("nothing was delivered", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
    }

    [Fact]
    public async Task An_answer_still_waiting_for_more_people_is_not_reported_as_recorded_when_it_cannot_be_written()
    {
        await using var records = new FlakyRecords();
        await using var world = await WorldAsync(records, minCount: 2);
        records.Failing = _ => true;

        var (status, text) = await ApiWorld.PostAsync(world.As("ann", "approver"), $"runs/{Run}/answers",
            """{ "wait_id": "w1", "outcome": "approved", "reason": "looks right" }""");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.DoesNotContain("people have answered", text, StringComparison.Ordinal);
        Assert.Empty(world.Temporal.Updates);
    }

    /// <summary>The update has taken effect by then, so the caller is told its result: a failure would invite them to send it again.</summary>
    [Theory]
    [MemberData(nameof(Deliveries))]
    public async Task A_result_that_cannot_be_written_is_still_the_reply(string path, string body)
    {
        await using var records = new FlakyRecords();
        await using var world = await WorldAsync(records);
        records.Failing = append => append > 1;

        var (status, text) = await ApiWorld.PostAsync(world.As("ada", "admin,approver"), path, body);

        Assert.True(status == HttpStatusCode.OK, text);
        Assert.Single(world.Temporal.Updates);
    }

    [Theory]
    [MemberData(nameof(Deliveries))]
    public async Task A_disconnect_after_delivery_does_not_lose_the_result(string path, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        var limit = TimeSpan.FromSeconds(30);
        await using var records = new FlakyRecords();
        await using var world = await WorldAsync(records);
        var delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Temporal.Delivering = () =>
        {
            delivering.SetResult();
            return reply.Task;
        };
        using var browser = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var http = world.As("ada", "admin,approver");

        var request = http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), browser.Token);
        await delivering.Task.WaitAsync(limit, ct);
        // The API has sent the update: the browser goes, and the workflow replies once the API has seen it go.
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watching = records.FirstAppend.Register(() => gone.SetResult());
        await browser.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await gone.Task.WaitAsync(limit, ct);
        reply.SetResult();

        Assert.Equal("recorded", await records.Written.Task.WaitAsync(limit, ct));
    }

    static async Task<ApiWorld> WorldAsync(FlakyRecords records, long minCount = 1)
    {
        var organisation = new OrganisationConfig("acme", [], new PolicyConfig([new ApprovalRule("*", ["approver"], minCount, false, new Cap<bool>(false, false))],
            null, null, null, null), "");
        var world = new ApiWorld(organisation, records: records);
        await world.RunAsync(Run, "acme/api");
        await world.WaitAsync(Run, "w1", "gate", "ticket.spec_approval");
        return world;
    }

    /// <summary>
    /// A SQLite store whose writes of answers and overrides can be made to fail, and which, like a store over a network,
    /// gives up on a write whose token is cancelled.
    /// </summary>
    sealed class FlakyRecords : IRecordStoreProvider, IAsyncDisposable
    {
        readonly string folder = Directory.CreateTempSubdirectory("ff-flaky-").FullName;
        readonly SqliteRecordStore inner;
        int appends;

        public FlakyRecords() => inner = new SqliteRecordStore(Path.Combine(folder, "records.db"));

        /// <summary>Whether the nth write of an answer or override (from 1) fails.</summary>
        public Func<int, bool> Failing { get; set; } = _ => false;

        /// <summary>The token of the first write of an answer or override: the request's.</summary>
        public CancellationToken FirstAppend { get; private set; }

        /// <summary>The result the second write of an answer or override recorded.</summary>
        public TaskCompletionSource<string> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProviderResult<Unit>> AppendAsync(RecordBatch records, CancellationToken cancellationToken)
        {
            var result = records.Answers?.SingleOrDefault()?.Result ?? records.Overrides?.SingleOrDefault()?.Result;
            if (result is null)
                return await inner.AppendAsync(records, cancellationToken);
            var append = Interlocked.Increment(ref appends);
            if (append == 1)
                FirstAppend = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            if (Failing(append))
                return ProviderResult<Unit>.Failure("unreachable", "the store is away");
            var appended = await inner.AppendAsync(records, cancellationToken);
            if (append == 2)
                Written.SetResult(result);
            return appended;
        }

        public Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
            inner.QueryAsync<T>(queryName, parameters, cancellationToken);

        public ProviderDescription Describe() => inner.Describe();

        public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => inner.CheckAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            TestFolders.Delete(folder);
            return ValueTask.CompletedTask;
        }
    }
}
