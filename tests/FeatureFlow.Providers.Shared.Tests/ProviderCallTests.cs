using System.Net;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Shared.Tests;

/// <summary>How providers pass errors on (docs/06 section 1.1): thrown inside, converted once, and never a cancellation.</summary>
public sealed class ProviderCallTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task A_thrown_error_becomes_the_result_unchanged()
    {
        var error = new ProviderError("rate_limited", "slow down", TimeSpan.FromSeconds(7), "a hint");

        var result = await ProviderCall.RunAsync<string>(() => throw new ProviderException(error));

        Assert.Same(error, result.Error);
        Assert.Equal("done", (await ProviderCall.RunAsync(() => Task.FromResult("done"))).Unwrap());
    }

    [Fact]
    public async Task A_cancellation_and_a_programming_error_pass_through()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProviderCall.RunAsync(() => Task.Delay(1000, cancelled.Token)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProviderCall.RunAsync<int>(() => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("forbidden", 1, true)]
    [InlineData("unauthenticated", 1, true)]
    [InlineData("forbidden", 2, false)]
    public async Task A_refused_operation_runs_once_more_with_a_fresh_credential(string fault, int refusals, bool recovers)
    {
        var calls = new List<bool>();
        var started = System.Diagnostics.Stopwatch.StartNew();

        var result = await ProviderCall.RunAsync(() => ProviderCall.WithFreshCredentialAsync(fresh =>
        {
            calls.Add(fresh);
            return calls.Count <= refusals ? throw ProviderCall.Failure(fault, "refused") : Task.FromResult("done");
        }, Delay, "check the key", Ct));

        Assert.Equal([false, true], calls);
        Assert.Equal(recovers, result.Ok);
        Assert.Equal(recovers ? null : "check the key", result.Error?.Hint);
        // Timers tick in whole milliseconds, so a 20 ms delay can measure a little under 20 ms on the stopwatch.
        Assert.True(started.Elapsed >= TimeSpan.FromMilliseconds(15), "the retry waited first");
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("rejected")]
    public async Task Other_errors_are_not_retried(string reason)
    {
        var calls = 0;

        var result = await ProviderCall.RunAsync(() => ProviderCall.WithFreshCredentialAsync<string>(_ =>
        {
            calls++;
            throw ProviderCall.Failure(reason, "no");
        }, Delay, null, Ct));

        Assert.Equal((1, reason), (calls, result.Error!.Reason));
    }

    [Fact]
    public async Task A_failed_connection_is_unreachable_and_the_clients_own_timeout_a_timeout()
    {
        Task<ProviderResult<int>> Call(Exception fault) =>
            ProviderCall.RunAsync(() => ProviderHttp.CallAsync<int>(() => throw fault, "no way: ", "too slow", Ct));

        Assert.Equal(new ProviderError("unreachable", "no way: refused"), (await Call(new HttpRequestException("refused"))).Error);
        Assert.Equal(new ProviderError("unreachable", "no way: broken"), (await Call(new IOException("broken"))).Error);
        Assert.Equal(new ProviderError("timeout", "too slow"), (await Call(new TaskCanceledException())).Error);
    }

    [Fact]
    public async Task The_callers_cancellation_is_not_a_timeout()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderCall.RunAsync(() => ProviderHttp.CallAsync<int>(() => throw new TaskCanceledException(), "", "", cancelled.Token)));
    }

    [Theory]
    [InlineData(401, "unauthenticated")]
    [InlineData(403, "forbidden")]
    [InlineData(404, "not_found")]
    [InlineData(409, "conflict")]
    [InlineData(429, "rate_limited")]
    [InlineData(400, "validation_failed")]
    [InlineData(422, "validation_failed")]
    [InlineData(503, "server_error")]
    [InlineData(418, "unexpected_response")]
    public void An_error_status_has_its_reason(int status, string reason) => Assert.Equal(reason, ProviderHttp.ReasonOf((HttpStatusCode)status));
}
