using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;
using Step = FeatureFlow.Model.Plans.Step;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    sealed partial class Handlers
    {
        /// <summary>Decisions: answers to waits, and aborting a run.</summary>
        public void MapDecisions(WebApplication app)
        {
            app.MapPost("/runs/{id}/answers", (HttpContext c, string id) => access.Guard(c, caller => AnswerAsync(c, caller, id)))
                .Taking<AnswerRequest>().Described<AnswerResponse>("answer", 200, 400, 403, 404, 409, 503).Produces<AnswerResponse>(202);
            app.MapPost("/runs/{id}/abort", (HttpContext c, string id) => access.Guard(c, caller => AbortAsync(c, caller, id)))
                .Taking<AbortRequest>().Described<AnswerResponse>("abortRun", 200, 400, 403, 404, 409, 503);
            app.MapGet("/runs/{id}/findings", (HttpContext c, string id) => access.Guard(c, caller => FindingsAsync(c, caller, id)))
                .Described<FindingsResponse>("getFindings", 200, 404);
            app.MapGet("/runs/{id}/findings/{finding}", (HttpContext c, string id, string finding) => access.Guard(c, caller => FindingAsync(c, caller, id, finding)))
                .Described<FindingDetail>("getFinding", 200, 404);
        }

        public async Task<IResult> AnswerAsync(HttpContext context, Caller caller, string id)
        {
            var (body, malformed) = await BodyAsync<AnswerRequest>(context);
            if (body is null)
                return malformed!;
            var waitId = body.WaitId;
            var run = await access.VisibleRunAsync(caller, id, context.RequestAborted);
            var wait = run is null ? null : (await services.Records.QueryAsync<WaitRecord>(Queries.Waits, new Dictionary<string, string> { ["run_id"] = id }, context.RequestAborted)).Unwrap()
                .FirstOrDefault(w => w.WaitId == waitId);
            if (run is null || wait is null || wait.Kind == "")
                return Error(404, $"no wait {waitId} in run {id}");

            var outcome = body.Outcome;
            var action = body.Action;
            if (wait.Kind == "patch_approval" && action is null && outcome is "approve" or "reject")
                (action, outcome) = (outcome, null);
            // F8: the actor is the authenticated caller; the body cannot name one.
            var args = new AnswerArgs(waitId, caller.Actor, outcome, action, body.StepId, body.CleanUp, body.Attempts, body.Status, Reason: body.Reason, Skips: body.Skips);
            if (body.Artifacts is { } given)
            {
                // The caller may answer before anything they sent is stored or checked (A10's validators may call providers).
                if (await decisions.DecisionTypesAsync(run, wait, context.RequestAborted) is not { } types)
                    return Decisions.NoLibraryRules(run, wait);
                if (decisions.CheckAnswer(caller, run, wait, types, outcome ?? action).Refusal is { } refused)
                    return refused;
                // What the person produced, such as a triage of findings (LOG 248), stored and sent by reference on the one answer path.
                var (stored, problem) = await StoreAnswerArtifactsAsync(given, context.RequestAborted);
                if (problem is not null)
                    return Error(400, problem);
                if (wait.Kind == "gate" && outcome is not null && await AnswerArtifactErrorsAsync(run, wait, outcome, given, stored!, context.RequestAborted) is { Count: > 0 } errors)
                    return Results.Json(new ErrorResponse($"the answer's artifacts do not fit their types ({errors.Count} errors)", errors), Json, statusCode: 400);
                args = args with { Artifacts = stored };
            }

            return await decisions.SubmitAnswerAsync(context, caller, run, wait, args);
        }

        /// <summary>The most an answer may carry: a person's triage or another small document, not a repository's files.</summary>
        const int AnswerArtifacts = 16, AnswerArtifactBytes = 1 << 20;

        /// <summary>
        /// What a person produced in answering, such as a triage of findings (LOG 202, 248): each artifact by declared name,
        /// given as text, stored now so the answer carries references. The decision's outcome must promise each name (the run
        /// refuses others); its content is checked by the step that reads it.
        /// </summary>
        async Task<(IReadOnlyDictionary<string, string>? Stored, string? Problem)> StoreAnswerArtifactsAsync(IReadOnlyDictionary<string, string> artifacts, CancellationToken ct)
        {
            if (artifacts.Count > AnswerArtifacts)
                return (null, $"artifacts is a map of at most {AnswerArtifacts} artifact names to their content");
            var stored = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, text) in artifacts)
            {
                if (text.Trim().Length == 0)
                    return (null, $"artifact {name} must be given as text");
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                if (bytes.Length > AnswerArtifactBytes)
                    return (null, $"artifact {name} is {bytes.Length} bytes; an answer's artifacts are at most {AnswerArtifactBytes}");
                stored[name] = (await services.Artifacts.PutAsync(new MemoryStream(bytes), ct)).Unwrap().Id;
            }

            return (stored, null);
        }

        /// <summary>
        /// Each artifact of a gate's answer checked against the type the wait's step declares for it under <paramref name="outcome"/>
        /// (A10), as the engine checks what an agent reports (LOG 246): it reads in its format, fits its schema or Markdown
        /// structure, and passes the type's validators, with the run's ledger. A validator this API's providers do not offer, or
        /// one that fails, is left to the engine: the content is still checked against the type. An artifact with no declared
        /// type, or a plan that does not load, is not checked here.
        /// </summary>
        async Task<IReadOnlyList<string>> AnswerArtifactErrorsAsync(RunRecord run, WaitRecord wait, string outcome, IReadOnlyDictionary<string, string> texts,
            IReadOnlyDictionary<string, string> stored, CancellationToken ct)
        {
            if ((await plans.LoadPlanAsync(run, null, null, ct)).Plan is not { } loaded || loaded.Plan.StepById(wait.StepId) is not { } step)
                return [];
            var success = step.Outcomes().Any(o => o.Name == outcome && o.Class == OutcomeClass.Success);
            IReadOnlyList<FindingRecord>? ledger = null;
            var errors = new List<string>();
            foreach (var (name, text) in texts)
            {
                if (step.Produces.FirstOrDefault(p => p.Name == name && (p.Outcome == outcome || (p.Outcome is null && success)))?.Type is not { Reference: { } reference } declared
                    || loaded.Libraries.Resolve(reference)?.ArtifactType(reference.Name) is not { } type)
                    continue;
                try
                {
                    if (type.Validators.Count > 0)
                        ledger ??= (await services.Records.QueryAsync<FindingRecord>(Queries.Findings, new Dictionary<string, string> { ["run_id"] = run.RunId }, ct)).Unwrap();
                    errors.AddRange(await ArtifactTypeCheck.CheckAsync(type, name, declared.Text, name, text, stored[name], services.Providers, ledger ?? [], ct));
                }
                catch (ArtifactCheckException)
                {
                    errors.AddRange(ArtifactContent.Check(type, text, name).Select(e => $"artifact '{name}' ({name}): {e}"));
                }
            }

            return errors;
        }

        /// <summary>
        /// The run's findings ledger, as a person triaging it needs it: every finding of the run and its children, with its ledger
        /// id and state, whether it needs a person and who decided it, who raised it, and whether it may be marked fixed (A6).
        /// </summary>
        public async Task<IResult> FindingsAsync(HttpContext context, Caller caller, string id)
        {
            var ct = context.RequestAborted;
            if (await access.VisibleRunAsync(caller, id, ct) is null)
                return Error(404, $"no run {id}");
            var ledger = await FindingReads.LedgerAsync(services, id, ct);
            var reads = new FindingReads(services, access, plans, ledger, ct);
            var views = new List<FindingView>();
            foreach (var f in ledger.Findings)
                views.Add(await reads.ViewAsync(f));
            return Results.Json(new FindingsResponse(views), Json);
        }

        /// <summary>A finding of the run's ledger (its children's included), as <see cref="FindingsAsync"/> shows it, and its history, oldest first (A6).</summary>
        public async Task<IResult> FindingAsync(HttpContext context, Caller caller, string id, string finding)
        {
            var ct = context.RequestAborted;
            if (await access.VisibleRunAsync(caller, id, ct) is null)
                return Error(404, $"no run {id}");
            var ledger = await FindingReads.LedgerAsync(services, id, ct);
            if (ledger.Findings.FirstOrDefault(f => f.FindingId == finding) is not { } found)
                return Error(404, $"no finding {finding} in run {id}");
            var reads = new FindingReads(services, access, plans, ledger, ct);
            return Results.Json(new FindingDetail(await reads.ViewAsync(found), reads.HistoryOf(found).Select(e =>
                new FindingEventView(e.Kind, e.State, e.Actor, e.Reason, e.StepId, e.Revision, e.CodeChanged, e.At)).ToList()), Json);
        }

        public async Task<IResult> AbortAsync(HttpContext context, Caller caller, string id)
        {
            // A caller who does not view the run is told it does not exist, as on reads.
            if (await access.VisibleRunAsync(caller, id, context.RequestAborted) is not { } run)
                return Error(404, $"no run {id}");
            if (access.Refuse(caller, access.ScopeOf(run), access.RolesForKey(Overrides.Abort), "abort a run") is { } refused)
                return refused;
            var (body, malformed) = await BodyAsync<AbortRequest>(context);
            if (body is null)
                return malformed!;
            if (Decisions.ReasonRefused(body.Reason, required: true) is { } refusedReason)
                return refusedReason;
            var args = new AbortArgs(caller.Actor, body.Reason, body.ClosePullRequests);
            var text = args.ClosePullRequests ? args.Reason + " (close pull requests)" : args.Reason;
            return await decisions.DeliverAndRecordAsync(id, RunWorkflowNames.Abort, args,
                (state, result) => new RecordBatch(Answers: [new AnswerRecord(id, "abort", caller.Actor, text, result, DateTimeOffset.UtcNow, args.Reason, state)]),
                result => new AnswerResponse(result), context.RequestAborted);
        }
    }
}
