using FeatureFlow.Api.Contracts;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

/// <summary>
/// A run's plan: as it is, with the patch of a patch approval (<c>?proposed=</c>), or with the patch a step's agent has staged
/// (<c>?staged=</c>) (A8).
/// </summary>
sealed class PlanEndpoints(ApiServices services, RunAccess access, PlanReading plans)
{
    public void Map(WebApplication app)
    {
        app.MapGet("/runs/{id}/plan", (HttpContext c, string id, string? proposed, string? staged) => access.Guard(c, caller => PlanAsync(c, caller, id, proposed, staged)))
            .Described<PlanView>("getRunPlan", 200, 400, 404, 409).Produces(StatusCodes.Status204NoContent);
    }

    /// <summary>
    /// A run's current plan revision (G11; LOG 404): the latest revision the run indexed, rebuilt with the libraries
    /// locked when its root run started, as its readable form (docs/09 section 4.4) and as data, each step with its status
    /// from the run's timeline and open waits, whether a breakpoint is set on it, and the outcome it is skipped with; and its
    /// groups, counters and child runs (A2). A run that has indexed no revision yet answers 204: it has no plan to show,
    /// which is not a refusal (LOG 493). With <paramref name="proposed"/> naming an open patch approval, the plan as it would
    /// be with the patch applied, as the next revision, each step that differs marked (A8); 404 for no such wait, 409 when
    /// the patch does not load. With <paramref name="staged"/> naming a step, the plan as the patch its agent has staged
    /// would make it (<see cref="StagedPlanAsync"/>). Both at once is 400: they are two different plans.
    /// </summary>
    public async Task<IResult> PlanAsync(HttpContext context, Caller caller, string id, string? proposed, string? staged)
    {
        var ct = context.RequestAborted;
        if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
            return Error(404, $"no run {id}");
        if (proposed is not null && staged is not null)
            return Error(400, "give proposed or staged, not both: each is a plan of its own");
        var (loaded, refusal) = await plans.LoadPlanAsync(run, revision: null, extraPatch: null, ct);
        if (refusal is { Status: 204 })
            return Results.NoContent();
        if (refusal is not null)
            return Error(refusal.Status, refusal.Message);
        var state = await plans.RunStateAsync(id, ct);
        if (staged is not null)
            return await StagedPlanAsync(run, staged, loaded!, state, ct);
        if (proposed is null)
            return Results.Json(PlanReading.PlanViewOf(id, loaded!, state), Json);
        if (state.OpenWaits.FirstOrDefault(w => w.WaitId == proposed && w.Patch is not null) is not { Patch: { } patch })
            return Error(404, $"run {id} has no open patch approval {proposed}");
        var (next, notLoaded) = await plans.LoadPlanAsync(run, revision: null, extraPatch: patch.Document, ct);
        return notLoaded is not null
            ? Error(409, $"the patch of {proposed} does not apply: {notLoaded.Message}")
            : Results.Json(PlanReading.PlanViewOf(id, next!, state, current: loaded, revision: loaded!.Source.Revision + 1), Json);
    }

    /// <summary>
    /// The plan as the patch the step's agent has staged would make it (A8), marked against the current plan as a proposed
    /// one is: the step's latest execution must still run and its staged patch target this run (<c>self</c>), else 404; 409
    /// when the patch does not apply.
    /// </summary>
    async Task<IResult> StagedPlanAsync(RunRecord run, string step, LoadedPlan current, PlanReading.RunState state, CancellationToken ct)
    {
        var latest = StepExecutions.RunsOf(state.Timeline, step).LastOrDefault();
        var events = latest is { EndedAt: null }
            ? (await services.Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents,
                new Dictionary<string, string> { ["step_key"] = $"{run.RunId}/{step}/{latest.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)}" }, ct)).Unwrap()
            : [];
        if (latest is null || StepExecutions.StagedOf(latest.Number, events) is not { Target: "self" } patch)
            return Error(404, $"step {step} of run {run.RunId} has no plan change staged for this run");
        var (next, notLoaded) = await plans.LoadPlanAsync(run, revision: null, extraPatch: patch.Patch, ct);
        return notLoaded is not null
            ? Error(409, $"the patch staged by {step} does not apply: {notLoaded.Message}")
            : Results.Json(PlanReading.PlanViewOf(run.RunId, next!, state, current: current, revision: current.Source.Revision + 1), Json);
    }
}
