using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    /// <summary>The run that restarts a run, as its restart was recorded on it; null when none does.</summary>
    static string? RestartedAs(IEnumerable<OverrideRecord> overrides) =>
        overrides.LastOrDefault(o => o.Key == Overrides.Restart)?.Change.GetValueOrDefault("run_id");

    sealed partial class Handlers
    {
        /// <summary>
        /// Restarting an ended run (docs/05 section 5): a new run linked to it, with its template, parameters, library versions and
        /// work branch, that begins at a step of its plan, or at the first. 409 is only for what the caller may accept: a default
        /// branch without protection, as for a start, and protected steps left unrun; every other refusal is 400.
        /// </summary>
        public void MapRestart(WebApplication app) =>
            app.MapPost("/runs/{id}/restart", (HttpContext c, string id) => access.Guard(c, caller => RestartAsync(c, caller, id)))
                .Taking<RestartRunRequest>().Described<StartRunResponse>("restartRun", 201, 400, 403, 404, 409, 503);

        public async Task<IResult> RestartAsync(HttpContext context, Caller caller, string id)
        {
            var ct = context.RequestAborted;
            var (body, malformed) = await BodyAsync<RestartRunRequest>(context);
            if (body is null)
                return malformed!;
            if (Decisions.ReasonRefused(body.Reason, required: false) is { } refusedReason)
                return refusedReason;
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            if (access.Refuse(caller, access.ScopeOf(run), access.RolesForKey(Overrides.Restart), "restart a run") is { } refused)
                return refused;
            if (access.RefuseSkips(caller, access.ScopeOf(run), body.Skips) is { } refusedSkips)
                return refusedSkips;
            if (run.ParentRunId is { } parent)
                return Error(400, $"run {id} was started by run {parent}: restart the run at the top of its tree, from the step that started this one");
            if (RunAccess.Active(run))
                return Error(400, $"run {id} has not ended");
            var p = new Dictionary<string, string> { ["run_id"] = id };
            if (RestartedAs((await services.Records.QueryAsync<OverrideRecord>(Queries.Overrides, p, ct)).Unwrap()) is { } later)
                return AlreadyRestarted(id, later);
            var kept = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, p, ct)).Unwrap().Where(a => a.RunId == id && a.StepId == "").ToList();
            if (kept.FirstOrDefault(a => a.Name == ArtifactNames.RunStart) is not { } first || await plans.LockOfAsync(run, ct) is not { } lockRef)
                return Error(400, $"run {id} was started before runs could be restarted");
            var was = JsonSerializer.Deserialize<RunStart>(await plans.ReadTextAsync(first.Ref, ct), Stored)!;

            // One run at a time goes on with a work branch, so a run's restart has one id: of two requests at once, Temporal starts
            // the first and refuses the second. A restart whose start failed is a run of its own, and is restarted as one.
            var runId = RunId(SHA256.HashData(Encoding.UTF8.GetBytes("restart " + id)));
            var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason;
            // A run that never reached its first step has no state of its own: it goes on from what it was itself to go on from, if anything.
            var at = kept.FirstOrDefault(a => a.Name == ArtifactNames.RunState) is { } state ? new RestartPoint(id, state.Ref, null, "", null) : was.Restart;
            if (at is null && body.StepId is not null)
                return Error(400, $"run {id} ended before its first step: re-run it from the start");
            if (at is not null)
            {
                at = at with { StepId = body.StepId, Actor = caller.Actor, Reason = reason, Skips = body.Skips };
                var (libraries, _) = await plans.LockedLibrariesAsync(lockRef, new DiagnosticBag(), ct);
                if (RunCore.Restart(libraries, LibraryReference.TryParse(was.Template)!, RunCore.ReadState(await plans.ReadTextAsync(at.StateRef, ct)), runId, at).Refusal is { } error)
                    return Error(error.Confirm is null ? 400 : 409, $"run {id} cannot be restarted there: {error.Error}", error.Confirm);
            }

            if (!body.AcceptUnprotected && await UnprotectedAsync(was.Repositories, was.DryRun, ct) is { Count: > 0 } unprotected)
                return Error(409, string.Join("; ", unprotected));
            var start = was with
            {
                RunId = runId,
                LockRef = lockRef,
                Requester = caller.Actor,
                AcceptedUnprotected = body.AcceptUnprotected ? was.Repositories : null,
                RestartedFrom = id,
                WorkRunId = was.WorkRunId ?? id,
                Restart = at,
            };
            var change = new Dictionary<string, string> { ["run_id"] = runId };
            if (body.Skips is { Count: > 0 } skips)
                change["skips"] = string.Join(", ", skips);
            // Dated as the ended run: a second request's record then never replaces one the started run has written.
            return await LaunchAsync(start, run.UpdatedAt, new OverrideRecord(id, "override-" + Guid.NewGuid().ToString("N")[..12], Overrides.Restart, caller.Actor, reason, body.StepId,
                change, "restarted", DateTimeOffset.UtcNow, DeliveryStates.Delivered), ct);
        }

        static IResult AlreadyRestarted(string id, string later) => Error(400, $"run {id} was already restarted, as {later}: restart that run");
    }
}
