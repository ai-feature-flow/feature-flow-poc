using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Testing;

namespace FeatureFlow.Integration.Tests;

/// <summary>
/// An agent step whose sandbox takes longer to prepare than the activity's 30 second heartbeat timeout is not started a
/// second time while its worker lives: Temporal's own record shows one attempt.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlowPreparationTests
{
    [Fact]
    public async Task A_step_that_prepares_for_longer_than_the_heartbeat_timeout_is_started_once()
    {
        await using var h = await Harness.StartAsync("slow-setup", """{ implement: { outcome: implemented, artifacts: { notes: "Did it." } } }""",
            libraries: [Path.Combine(Harness.TestLibraries, "m4")]);
        // The manifest's setup command runs for over 40 seconds: one chunk is shown every 100 ms.
        h.Sandbox.On(new SandboxRule("dotnet tool restore", Chunks: Enumerable.Repeat("", 400).ToList()));

        var id = h.Start("m4:templates/agent_step", "--param", "ticket_id=T-201", "--param", "instruction=Do it.", "--repo", Harness.RepoName);
        var (_, end, error) = h.Cli("wait", id, "--timeout", "180");

        Assert.True(end.Trim() == $"run {id} completed", end + error + (await h.ShowAsync(id))["timeline"]!.ToJsonString());
        var history = await h.Client.GetWorkflowHandle(id).FetchHistoryAsync();
        var agentStep = history.Events.Single(e => e.ActivityTaskScheduledEventAttributes?.ActivityType.Name == "RunAgentStep").EventId;
        var started = history.Events.Single(e => e.ActivityTaskStartedEventAttributes?.ScheduledEventId == agentStep).ActivityTaskStartedEventAttributes;
        Assert.Equal(1, started.Attempt);
        var events = (await h.Host.Providers.Required<IRecordStoreProvider>("record_store").QueryAsync<AgentEventRecord>(Queries.AgentEvents,
            new Dictionary<string, string> { ["step_key"] = $"{id}/implement/1" }, TestContext.Current.CancellationToken)).Unwrap();
        var prepared = events.Single(e => e.Kind == "sandbox").At - events.Single(e => e.Kind == "start").At;
        Assert.True(prepared > TimeSpan.FromSeconds(31), $"the sandbox was prepared in {prepared}, too soon to prove anything");
    }
}
