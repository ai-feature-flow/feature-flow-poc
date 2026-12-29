using System.Collections.Concurrent;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api.Tests;

/// <summary>The API's record store, noting each query the API makes; the tests' own reads and writes go past it.</summary>
public sealed class CountingRecords(IRecordStoreProvider inner) : IRecordStoreProvider
{
    readonly ConcurrentQueue<string> queries = new();

    /// <summary>The names of the queries that <paramref name="request"/> makes, in alphabetical order.</summary>
    public async Task<IReadOnlyList<string>> DuringAsync(Func<Task> request)
    {
        queries.Clear();
        await request();
        return [.. queries.Order(StringComparer.Ordinal)];
    }

    public ProviderDescription Describe() => inner.Describe();
    public Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => inner.CheckAsync(cancellationToken);
    public Task<ProviderResult<Unit>> AppendAsync(RecordBatch records, CancellationToken cancellationToken) => inner.AppendAsync(records, cancellationToken);

    public Task<ProviderResult<IReadOnlyList<T>>> QueryAsync<T>(string queryName, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        // The change feed polls on its own clock, not for a request.
        if (queryName is not (Queries.Changes or Queries.LatestChange))
            queries.Enqueue(queryName);
        return inner.QueryAsync<T>(queryName, parameters, cancellationToken);
    }
}
