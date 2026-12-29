using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Shared;

/// <summary>
/// How a provider passes errors on (docs/06 section 1.1): the code inside it throws a <see cref="ProviderException"/>, its own
/// (<see cref="Failure"/>) or another provider's (<see cref="ProviderResult{T}.Unwrap"/>), and each public method turns it into
/// its result once, with <see cref="RunAsync{T}"/>. Any other exception, a cancellation among them, passes through.
/// </summary>
public static class ProviderCall
{
    public static async Task<ProviderResult<T>> RunAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return ProviderResult<T>.Success(await work());
        }
        catch (ProviderException e)
        {
            return new ProviderResult<T>(default, e.Error);
        }
    }

    public static Task<ProviderResult<Unit>> RunAsync(Func<Task> work) =>
        RunAsync(async () =>
        {
            await work();
            return default(Unit);
        });

    /// <summary>An expected failure, to throw.</summary>
    public static ProviderException Failure(string reason, string message) => new(new ProviderError(reason, message));

    /// <summary>
    /// Runs <paramref name="work"/>, and once more, after <paramref name="delay"/> and with a freshly issued credential (its
    /// argument is true), when the remote refused it as a configuration fault (<see cref="ProviderError.IsConfigurationFault"/>).
    /// A second refusal is thrown with <paramref name="hint"/>, for the engine to stop for a person.
    /// </summary>
    public static async Task<T> WithFreshCredentialAsync<T>(Func<bool, Task<T>> work, TimeSpan delay, string? hint, CancellationToken cancellationToken)
    {
        try
        {
            return await work(false);
        }
        catch (ProviderException e) when (e.Error.IsConfigurationFault)
        {
        }

        await Task.Delay(delay, cancellationToken);
        try
        {
            return await work(true);
        }
        catch (ProviderException e) when (hint is not null && e.Error.IsConfigurationFault)
        {
            throw new ProviderException(e.Error.WithFaultHint(hint));
        }
    }
}
