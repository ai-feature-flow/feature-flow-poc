using System.Net;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Temporalio.Exceptions;

namespace FeatureFlow.Api.Tests;

/// <summary>
/// <c>GET /runs/{id}/actions</c>: the caller's roles as <c>POST /runs/{id}/overrides</c> asks them, and for the rest the run's
/// own answer, passed on as it gave it; and what a run that has ended or does not answer shows.
/// </summary>
public sealed class RunActionsTests : IAsyncDisposable
{
    const string Run = "r";

    readonly ApiWorld world = new();

    public ValueTask DisposeAsync() => world.DisposeAsync();

    async Task<RunActionsView> ActionsAsync(string roles)
    {
        using var response = await world.As("ann", roles).GetAsync($"runs/{Run}/actions", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<RunActionsView>(body, ApiJson.Options)!;
    }

    [Fact]
    public async Task The_roles_are_the_apis_and_the_rest_is_the_runs_own_answer()
    {
        await world.RunAsync(Run);
        IReadOnlyList<string>? asked = null;
        world.Temporal.Steering = variants =>
        {
            asked = variants;
            return new RunSteering(null, [new StepSteering("review", new Dictionary<string, string> { ["skip"] = "review is protected" }, ["accepted"])]);
        };

        var steerer = await ActionsAsync("steerer");

        // A steerer holds no variant and may not change a role: the reason is the one the override itself is refused with.
        Assert.Equal<string>([], asked!);
        var (status, refusal) = await ApiWorld.PostAsync(world.As("ann", "steerer"), $"runs/{Run}/overrides", """{ "key": "change_role", "step_id": "review", "change": { "role": "std:roles/designer" } }""");
        Assert.Equal(HttpStatusCode.Forbidden, status);
        var (key, why) = Assert.Single(steerer.Refused);
        Assert.Equal((Overrides.ChangeRole, JsonSerializer.Deserialize<ErrorResponse>(refusal, ApiJson.Options)!.Error), (key, why));
        var step = Assert.Single(steerer.Steps);
        Assert.Equal(("review", "review is protected"), (step.StepId, step.Refused["skip"]));
        Assert.Equal(["accepted"], step.SkipOutcomes);

        Assert.Empty((await ActionsAsync("admin")).Refused);
        Assert.Equal([.. Overrides.Variants.Values.SelectMany(v => v).Order()], asked!.Order());
    }

    [Fact]
    public async Task A_caller_who_may_use_no_key_is_told_so_without_asking_the_run()
    {
        await world.RunAsync(Run);

        var actions = await ActionsAsync("viewer");

        Assert.Equal(RunCore.StepKeys.Order(), actions.Refused.Keys.Order());
        Assert.StartsWith("ann may not use the skip override", actions.Refused["skip"], StringComparison.Ordinal);
        Assert.Empty(actions.Steps);
    }

    [Fact]
    public async Task An_ended_run_is_not_asked_and_refuses_every_key()
    {
        await world.Records.AppendAsync(new RecordBatch([new RunRecord(Run, null, "std:templates/ticket_delivery", "completed", "x", [], false, DateTimeOffset.UtcNow, null)]),
            TestContext.Current.CancellationToken);

        var actions = await ActionsAsync("admin");

        Assert.Equal(RunCore.StepKeys.Order(), actions.Refused.Keys.Order());
        Assert.All(actions.Refused.Values, why => Assert.Equal("the run has ended (completed)", why));
    }

    [Fact]
    public async Task A_run_that_does_not_answer_refuses_every_key_and_says_its_worker_may_be_down()
    {
        await world.RunAsync(Run);
        world.Temporal.Steering = _ => throw new RpcException(RpcException.StatusCode.DeadlineExceeded, "Timeout expired", null);

        var actions = await ActionsAsync("admin");

        Assert.Equal(RunCore.StepKeys.Order(), actions.Refused.Keys.Order());
        Assert.All(actions.Refused.Values, why => Assert.Equal("the run does not answer; its worker may be down (Timeout expired)", why));
    }

    [Fact]
    public async Task A_starting_run_refuses_every_key_with_its_own_reason()
    {
        await world.RunAsync(Run);
        world.Temporal.Steering = _ => new RunSteering("the run is starting", []);

        Assert.All((await ActionsAsync("admin")).Refused.Values, why => Assert.Equal("the run is starting", why));
    }
}
