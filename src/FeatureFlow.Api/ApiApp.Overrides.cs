using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Temporalio.Client;
using Temporalio.Exceptions;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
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
        /// <summary>
        /// Run-time overrides other than answers and aborts (docs/05 section 5), delivered as the workflow's override update:
        /// <c>POST /runs/{id}/overrides</c> with <c>key</c>, <c>step_id</c>, <c>reason</c> and <c>change</c> (the key's arguments
        /// by name, as <see cref="OverrideArgs"/> lists them). The API authorises the key in the run's scope, passes the variants
        /// the caller also holds, and records the override with the authenticated actor before and after delivery (LOG 203).
        /// </summary>
        public void MapOverrides(WebApplication app)
        {
            app.MapPost("/runs/{id}/overrides", (HttpContext c, string id) => access.Guard(c, caller => OverrideAsync(c, caller, id)))
                .Taking<OverrideRequest>().Described<OverrideResponse>("applyOverride", 200, 400, 403, 404, 409, 503);
            app.MapGet("/runs/{id}/actions", (HttpContext c, string id) => access.Guard(c, caller => ActionsAsync(c, caller, id)))
                .Described<RunActionsView>("getRunActions", 200, 404);
        }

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
            if (Decisions.ReasonRefused(body.Reason, required: key is Overrides.OverrideLibrary or Overrides.RaiseWorkItems) is { } refusedReason)
                return refusedReason;
            var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason;
            var change = new Dictionary<string, string>(body.Change ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            if (key == Overrides.Instruct && InstructionRefused(change.GetValueOrDefault("text")) is { } refusedText)
                return refusedText;

            // A caller who does not view the run is told it does not exist, as on reads.
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            var scope = access.ScopeOf(run);
            if (access.WhyNotUse(caller, scope, key) is { } refused)
                return Error(403, refused);
            if (access.RefuseSkips(caller, scope, Impact.Of(change).Skips) is { } refusedSkips)
                return refusedSkips;
            // The limit is the whole tree's, so it is raised, and authorised, on the root.
            if (key == Overrides.RaiseWorkItems && run.ParentRunId is { } parent)
                return Error(409, $"run {id} is a child of {parent}: its tree's work-item limit is raised on the root run");

            // F8: the actor is the authenticated caller; an actor in the body is ignored.
            var args = new OverrideArgs("override-" + Guid.NewGuid().ToString("N")[..12], key, caller.Actor, reason, body.StepId, change,
                access.VariantsHeld(caller, scope, key));
            return await decisions.DeliverAndRecordAsync(id, RunWorkflowNames.Override, args,
                (state, result) => new RecordBatch(Overrides: [new OverrideRecord(id, args.OverrideId, key, caller.Actor, reason, args.StepId, change, result, DateTimeOffset.UtcNow, state)]),
                result => new OverrideResponse(args.OverrideId, result), ct);
        }

        /// <summary>How long a run has to say what it takes: enough for a worker to read a long run's history again.</summary>
        static readonly TimeSpan SteeringTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// What the caller may do at each step of the run now, for a viewer of it. The caller's roles are the API's to say; the
        /// rest is the run's own answer, asked of it now (<see cref="RunCore.Steering"/>), since the records do not hold all it
        /// decides from. A run that has ended is not asked, nor is one whose caller may use none of the keys.
        /// </summary>
        public async Task<IResult> ActionsAsync(HttpContext context, Caller caller, string id)
        {
            var ct = context.RequestAborted;
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            var scope = access.ScopeOf(run);
            var refused = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in RunCore.StepKeys)
                if (access.WhyNotUse(caller, scope, key) is { } why)
                    refused[key] = why;
            var steering = !RunAccess.Active(run) ? new RunSteering($"the run has ended ({run.Status})", [])
                : refused.Count == RunCore.StepKeys.Count ? new RunSteering(null, [])
                : await SteeringAsync(id, Overrides.Variants.Keys.SelectMany(key => access.VariantsHeld(caller, scope, key)).ToList(), ct);
            if (steering.Refused is { } none)
                foreach (var key in RunCore.StepKeys)
                    refused.TryAdd(key, none);
            return Results.Json(new RunActionsView(refused, steering.Steps.Select(s => new StepActionsView(s.StepId, s.Refused, s.SkipOutcomes)).ToList()), Json);
        }

        /// <summary>The run's own answer; where it gives none, as when no worker runs it, that is why it takes nothing: an override would not reach it either.</summary>
        async Task<RunSteering> SteeringAsync(string id, IReadOnlyList<string> variants, CancellationToken ct)
        {
            try
            {
                return await services.Client.GetWorkflowHandle(id).QueryAsync<RunSteering>(RunWorkflowNames.Steering, [variants],
                    new WorkflowQueryOptions { Rpc = new RpcOptions { Timeout = SteeringTimeout, Retry = false, CancellationToken = ct } });
            }
            catch (Exception e) when (e is RpcException or WorkflowQueryFailedException && !ct.IsCancellationRequested)
            {
                return new RunSteering($"the run does not answer; its worker may be down ({e.Message})", []);
            }
        }
    }
}
