using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    /// <summary>
    /// Run-time overrides other than answers and aborts (docs/05 section 5), delivered as the workflow's override update:
    /// <c>POST /runs/{id}/overrides</c> with <c>key</c>, <c>step_id</c>, <c>reason</c> and <c>change</c> (the key's arguments
    /// by name, as <see cref="OverrideArgs"/> lists them). The API authorises the key in the run's scope, passes the variants
    /// the caller also holds, and records the override with the authenticated actor before and after delivery (LOG 203).
    /// </summary>
    static void MapOverrides(WebApplication app, Handlers api)
    {
        app.MapPost("/runs/{id}/overrides", (HttpContext c, string id) => api.Guard(c, caller => api.OverrideAsync(c, caller, id)))
            .Taking<OverrideRequest>().Described<OverrideResponse>("applyOverride", 200, 400, 403, 404, 409, 503);
    }

    /// <summary>The keys that have their own route: answers (and recovery at an intervention), aborts and restarts.</summary>
    static readonly IReadOnlyDictionary<string, string> OtherRoutes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Overrides.Answer] = "answer a decision with POST /runs/{id}/answers",
        [Overrides.AnswerQuestion] = "answer an agent's question with POST /runs/{id}/answers",
        [Overrides.Recover] = "recover at an intervention with POST /runs/{id}/answers",
        [Overrides.MergeAnyway] = "merge without evidence by answering the merge decision with POST /runs/{id}/answers",
        [Overrides.Abort] = "abort a run with POST /runs/{id}/abort",
        [Overrides.Restart] = "restart an ended run with POST /runs/{id}/restart",
    };

    sealed partial class Handlers
    {
        /// <summary>Why an <c>instruct</c> override's text is refused: missing or blank, or longer than the core allows (<see cref="Interpreter.RunCore.MaxInstructionBytes"/>); null when it is accepted.</summary>
        static IResult? InstructionRefused(string? text) =>
            string.IsNullOrWhiteSpace(text) ? Error(400, "change.text is required for instruct: the person's instructions for the step's next attempt")
            : System.Text.Encoding.UTF8.GetByteCount(text) > Interpreter.RunCore.MaxInstructionBytes
                ? Error(400, $"change.text may be at most {Interpreter.RunCore.MaxInstructionBytes} bytes of UTF-8 text")
            : null;

        public async Task<IResult> OverrideAsync(HttpContext context, Caller caller, string id)
        {
            var ct = context.RequestAborted;
            var (body, malformed) = await BodyAsync<OverrideRequest>(context);
            if (body is null)
                return malformed!;
            var key = body.Key;
            if (!Overrides.IsKey(key) || Overrides.Variants.Values.Any(v => v.Contains(key)))
                return Error(400, $"key must be one of {string.Join(", ", Overrides.DefaultRoles.Keys.Where(k => !OtherRoutes.ContainsKey(k) && !Overrides.Variants.Values.Any(v => v.Contains(k))))}" +
                                  " (a protected or beyond-ceiling variant is not asked for: the run applies it where the caller holds it)");
            if (OtherRoutes.TryGetValue(key, out var route))
                return Error(400, $"{key} is not made here: {route}");
            // A library override or a raised work-item limit is privileged and its reason is its audit trail (LOG 502); going
            // to a step and re-planning cancel the work in flight, so they need one too (plan s1.2); every other override's is optional.
            if (key is Overrides.GoTo or Overrides.Replan && string.IsNullOrWhiteSpace(body.Reason))
                return Error(400, $"reason is required: {key} cancels every step and wait in flight, and is recorded with the person's reason");
            if (ReasonRefused(body.Reason, required: key is Overrides.OverrideLibrary or Overrides.RaiseWorkItems) is { } refusedReason)
                return refusedReason;
            var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason;
            var change = new Dictionary<string, string>(body.Change ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            if (key == Overrides.Instruct && InstructionRefused(change.GetValueOrDefault("text")) is { } refusedText)
                return refusedText;

            // A caller who does not view the run is told it does not exist, as on reads.
            if (await VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            var scope = ScopeOf(run);
            if (Refuse(caller, scope, RolesForKey(key), $"use the {key} override") is { } refused)
                return refused;
            if (RefuseSkips(caller, scope, Impact.Of(change).Skips) is { } refusedSkips)
                return refusedSkips;
            // The limit is the whole tree's, so it is raised, and authorised, on the root.
            if (key == Overrides.RaiseWorkItems && run.ParentRunId is { } parent)
                return Error(409, $"run {id} is a child of {parent}: its tree's work-item limit is raised on the root run");

            // F8: the actor is the authenticated caller; an actor in the body is ignored.
            var args = new OverrideArgs("override-" + Guid.NewGuid().ToString("N")[..12], key, caller.Actor, reason, body.StepId, change,
                VariantsHeld(caller, scope, key));
            return await DeliverAndRecordAsync(id, RunWorkflowNames.Override, args,
                (state, result) => new RecordBatch(Overrides: [new OverrideRecord(id, args.OverrideId, key, caller.Actor, reason, args.StepId, change, result, DateTimeOffset.UtcNow, state)]),
                result => new OverrideResponse(args.OverrideId, result), ct);
        }
    }
}
