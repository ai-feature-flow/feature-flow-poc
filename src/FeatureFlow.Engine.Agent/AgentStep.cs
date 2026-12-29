using System.Text;
using System.Text.Json;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Providers.Abstractions;
using Microsoft.Extensions.Logging;
using Temporalio.Activities;
using Temporalio.Exceptions;
using static FeatureFlow.Engine.Agent.AgentActivities;

namespace FeatureFlow.Engine.Agent;

sealed partial class Run
{
    async Task<string> TextAsync(string reference)
    {
        await using var stream = Must(await owner.Store.GetAsync(new ArtifactRef(reference), ct));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    async Task<IReadOnlyList<AgentEventRecord>> EventsAsync(CancellationToken? cancellationToken = null) =>
        Must(await owner.Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents, new Dictionary<string, string> { ["step_key"] = key }, cancellationToken ?? ct));

    async Task<IReadOnlyList<ReportRecord>> ReportsAsync() =>
        Must(await owner.Records.QueryAsync<ReportRecord>(Queries.Reports, new Dictionary<string, string> { ["step_key"] = key }, ct));

    async Task RecordAsync(RecordBatch batch) => Must(await owner.Records.AppendAsync(batch, CancellationToken.None));

    Task EventAsync(string kind, string detail, AgentEventData? data = null) =>
        RecordAsync(new RecordBatch(AgentEvents: [new AgentEventRecord(key, kind, detail, DateTimeOffset.UtcNow, data)]));

    static string Trim(string text) => text.Length > 300 ? text[..300] + "..." : text;

    /// <summary>The manifest's <c>setup</c> or <c>after_changes</c> commands, in the checkout as the agent's user. A failing one fails the attempt.</summary>
    async Task ManifestCommandsAsync(IReadOnlyList<string> commands, string section)
    {
        foreach (var command in commands)
        {
            var run = Must(await sandboxes.RunAsync(sandbox, new SandboxCommand(["sh", "-c", command], null, paths.Checkout), $"{key}/{section}/{Guid.NewGuid():N}", ct,
                TimeSpan.FromMinutes(30)), $"run {section}");
            if (run.Exit != 0)
                throw new StepWorkException($"the manifest's {section} command '{command}' exited {run.Exit}: {Trim(run.Output)}");
            events.Add($"{section}: {command}");
        }
    }
}
