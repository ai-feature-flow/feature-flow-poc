using FeatureFlow.Providers.Abstractions;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace FeatureFlow.Engine;

/// <summary>A restart of an ended run: what the new run takes over from it, beside the state it begins from.</summary>
public sealed partial class RunActivities
{
    /// <summary>
    /// Gives a restarted run the records its steps read by run id: a copy of the ended run's artifact index, findings ledger with
    /// its history, and pull requests, and its child runs, which become the new run's, so their artifacts and findings
    /// stay in its tree. It waits, as a retry, until the ended run and its children have stopped: a cancelled step may still be
    /// writing after the run's end is recorded. Each write is kept once or replaces itself, so a retry changes nothing.
    /// </summary>
    async Task TakeOverAsync(string from, string to, CancellationToken ct)
    {
        async Task<IReadOnlyList<T>> ReadAsync<T>(string query, string parameter = "run_id")
        {
            var read = await services.RecordStore.QueryAsync<T>(query, new Dictionary<string, string> { [parameter] = from }, ct);
            return read.Ok ? read.Value! : throw new ApplicationFailureException($"record store: {read.Error!.Message}", errorType: "infrastructure");
        }

        var children = await ReadAsync<RunRecord>(Queries.Runs, "parent_run_id");
        foreach (var id in children.Select(c => c.RunId).Prepend(from))
            if (await StillRunningAsync(id, ct))
                throw new ApplicationFailureException($"{id} is still stopping", errorType: "waiting");

        var written = await services.RecordStore.AppendAsync(new RecordBatch(
            Runs: children.Select(c => c with { ParentRunId = to }).ToList(),
            Artifacts: (await ReadAsync<ArtifactRecord>(Queries.Artifacts)).Where(a => a.RunId == from && a.StepId.Length > 0)
                .Select(a => a with { RunId = to }).ToList(),
            Findings: (await ReadAsync<FindingRecord>(Queries.Findings)).Where(f => f.RunId == from).Select(f => f with { RunId = to }).ToList(),
            FindingEvents: (await ReadAsync<FindingEventRecord>(Queries.FindingEvents)).Select(e => e with { RunId = to }).ToList(),
            PullRequests: (await ReadAsync<PullRequestRecord>(Queries.PullRequests)).Select(p => p with { RunId = to }).ToList()), ct);
        if (!written.Ok)
            throw new ApplicationFailureException($"record store: {written.Error!.Message}", errorType: "infrastructure");
    }

    /// <summary>Whether a run's workflow is still open; one Temporal no longer holds has ended.</summary>
    async Task<bool> StillRunningAsync(string workflowId, CancellationToken ct)
    {
        if (client is null)
            return false;
        try
        {
            return (await client.GetWorkflowHandle(workflowId).DescribeAsync(new() { Rpc = new RpcOptions { CancellationToken = ct } })).Status
                   == WorkflowExecutionStatus.Running;
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.NotFound)
        {
            return false;
        }
    }
}
