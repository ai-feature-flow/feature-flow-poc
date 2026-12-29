using System.Net;
using System.Net.Sockets;

namespace FeatureFlow.Providers.Shared;

/// <summary>The HTTP failures every remote system has in common, by docs/06 section 1.1's reasons.</summary>
public static class ProviderHttp
{
    /// <summary>
    /// Sends a request and reads its answer. A connection that fails, or breaks while the answer is read, is
    /// <c>unreachable</c> (<paramref name="unreachable"/>, then the fault); the client's own timeout is <c>timeout</c>. The
    /// caller's cancellation passes through.
    /// </summary>
    public static async Task<T> CallAsync<T>(Func<Task<T>> call, string unreachable, string timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException)
        {
            throw ProviderCall.Failure("unreachable", unreachable + e.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProviderCall.Failure("timeout", timeout);
        }
    }

    /// <summary>The reason for an error status. A provider maps first what its remote system means differently.</summary>
    public static string ReasonOf(HttpStatusCode status) => (int)status switch
    {
        401 => "unauthenticated",
        403 => "forbidden",
        404 => "not_found",
        409 => "conflict",
        429 => "rate_limited",
        400 or 422 => "validation_failed",
        >= 500 => "server_error",
        _ => "unexpected_response",
    };
}
