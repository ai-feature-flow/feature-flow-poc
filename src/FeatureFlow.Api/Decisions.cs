using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Temporalio.Exceptions;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

/// <summary>
/// A person's decision on a run: who may answer a wait, the one path every answer takes, and the delivery of answers, aborts and
/// overrides to the run, each recorded before and after.
/// </summary>
sealed class Decisions(ApiServices services, ILogger logger, RunAccess access, PlanReading plans)
{
    /// <summary>
    /// Every way a person answers a wait goes through here, so approval applies to all of them: one choice, an outcome
    /// or an action, a reason where the choice needs one (<see cref="WaitRecord.ReasonRequired"/>), then
    /// <see cref="CheckAnswer"/> (roles, <c>from_chat</c>, the local token and <c>min_count</c>), then <c>min_count</c>
    /// itself, distinct people whose latest answers are the same before the answer is delivered, each recorded as
    /// given. The answer is recorded with the authenticated actor, then delivered as the <c>answer</c> update.
    /// </summary>
    public async Task<IResult> SubmitAnswerAsync(HttpContext context, Caller caller, RunRecord run, WaitRecord wait, AnswerArgs args)
    {
        var ct = context.RequestAborted;
        // The engine acts on one of them, by the kind of wait; with both, the checks here could judge the other.
        if (args.Outcome is not null && args.Action is not null)
            return Error(400, "an answer gives an outcome or an action, not both");
        if (ReasonRefused(args.Reason, required: wait.ReasonRequired?.Contains(args.Outcome ?? args.Action) == true) is { } refusedReason)
            return refusedReason;
        args = args with { Reason = string.IsNullOrWhiteSpace(args.Reason) ? null : args.Reason };
        var scope = access.ScopeOf(run);
        if (await DecisionTypesAsync(run, wait, ct) is not { } types)
            return NoLibraryRules(run, wait);
        var check = CheckAnswer(caller, run, wait, types, args.Outcome ?? args.Action);
        if (check.Refusal is { } refused)
            return refused;
        if (access.RefuseSkips(caller, scope, args.Skips) is { } refusedSkips)
            return refusedSkips;
        var rule = check.Approval;
        var grant = wait.Kind == "intervention" && args.Action == Overrides.GrantAttempts;

        args = args with
        {
            Actor = caller.Actor,
            BeyondHardCeiling = grant && access.VariantsHeld(caller, scope, Overrides.GrantAttempts).Contains(Overrides.GrantAttemptsBeyond),
        };
        var minCount = check.MinCount;
        if (minCount > 1)
        {
            var answers = (await services.Records.QueryAsync<AnswerRecord>(Queries.Answers,
                new Dictionary<string, string> { ["run_id"] = run.RunId }, ct)).Unwrap();
            var people = PendingAnswers(wait, answers).Where(a => a.Actor != caller.Actor && SameWay(a.Answer, args))
                .Select(a => (a.Actor, a.Reason)).Append((caller.Actor, args.Reason)).ToList();
            if (people.Count < minCount)
            {
                var progress = $"{people.Count} of {minCount} people have answered this way ({rule.Source})";
                var recorded = await services.Records.AppendAsync(new RecordBatch(Answers: [new AnswerRecord(run.RunId, wait.WaitId, caller.Actor,
                    JsonSerializer.Serialize(args, Stored),
                    "pending: " + progress, DateTimeOffset.UtcNow, args.Reason, DeliveryStates.Pending)]), ct);
                if (!recorded.Ok)
                    return NotRecorded(run.RunId, recorded.Error!);
                return Results.Json(new AnswerResponse("recorded: " + progress), Json, statusCode: 202);
            }

            // Every person who answered is the actor of the delivered answer, and the reasons given are its reason.
            var reasons = people.Where(p => p.Reason is not null).Select(p => $"{p.Actor}: {p.Reason}").ToList();
            args = args with
            {
                Actor = string.Join(", ", people.Select(p => p.Actor)),
                Reason = reasons.Count == 0 ? null : string.Join("; ", reasons),
            };
        }

        var answerText = JsonSerializer.Serialize(args, Stored);
        return await DeliverAndRecordAsync(run.RunId, RunWorkflowNames.Answer, args,
            (state, result) => new RecordBatch(Answers: [new AnswerRecord(run.RunId, wait.WaitId, caller.Actor, answerText, result,
                DateTimeOffset.UtcNow, args.Reason, state)]),
            result => new AnswerResponse(result), ct);
    }

    /// <summary>
    /// The answers to a wait that count towards <c>min_count</c>: each person's latest, where it still waits for more
    /// people. A later answer replaces the person's earlier one, whichever way it went.
    /// </summary>
    public static IEnumerable<AnswerRecord> PendingAnswers(WaitRecord wait, IEnumerable<AnswerRecord> answers) =>
        answers.Where(a => a.WaitId == wait.WaitId).GroupBy(a => a.Actor, StringComparer.Ordinal).Select(g => g.Last())
            .Where(a => a.State == DeliveryStates.Pending);

    /// <summary>Whether a recorded answer is the same answer as <paramref name="args"/>, whoever gave it and whatever their reason.</summary>
    public static bool SameWay(string recorded, AnswerArgs args)
    {
        try
        {
            return JsonSerializer.Deserialize<AnswerArgs>(recorded, Stored) is { } other
                && JsonSerializer.Serialize(other with { Actor = "", Reason = null }, Stored)
                    == JsonSerializer.Serialize(args with { Actor = "", Reason = null }, Stored);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// A 400 when a person gives no reason where one is <paramref name="required"/> (a choice that routes the step as a
    /// failure, merges without evidence or ends the run, an abort, a library override, raising a work-item limit, and
    /// granting or withdrawing a role), or a reason over <see cref="ApiApp.MaxReasonBytes"/>: it is carried in the
    /// run's state and its context for the next agent.
    /// </summary>
    public static IResult? ReasonRefused(string? reason, bool required) =>
        required && string.IsNullOrWhiteSpace(reason)
            ? Error(400, "reason is required: a rejection, merging without evidence, ending a run, an abort, a library override, " +
                "raising a work-item limit and granting or withdrawing a role are recorded with the person's reason")
        : reason is not null && Encoding.UTF8.GetByteCount(reason) > ApiApp.MaxReasonBytes
            ? Error(400, $"reason may be at most {ApiApp.MaxReasonBytes} bytes of UTF-8 text")
        : null;

    /// <summary>
    /// Whether the caller may answer the wait now, and if not the refusal; the one rule for the answer path and for
    /// <c>can_answer</c> on reads. A gate, question, patch approval or breakpoint needs the approval rule's roles in
    /// the run's scope; an intervention the <c>recover</c> override's, and <c>grant_attempts</c>'s as well for a grant
    /// (<paramref name="choice"/>; reads pass none). Merging without evidence needs the <c>merge_anyway</c> override's
    /// roles as well as the rule's, and is not given from chat, whose buttons carry no reason. Then <c>from_chat</c>,
    /// and beside OIDC, a credential with no identity-provider groups (the local token) is not a person who can be
    /// counted among several for <c>min_count</c>. <c>stalled</c> and <c>stuck</c> are the engine's status, which no
    /// one answers.
    /// </summary>
    public AnswerCheck CheckAnswer(Caller caller, RunRecord run, WaitRecord wait, IReadOnlyList<DecisionTypeItem> types, string? choice)
    {
        var scope = access.ScopeOf(run);
        var team = access.TeamOf(scope);
        var approval = Approval.For(wait.DecisionType, services.Organisation.Policy, team, types, wait.Kind);
        var intervention = wait.Kind == "intervention";
        var mergeAnyway = choice == Overrides.MergeAnyway && wait.Kind == "gate" && wait.DecisionType.EndsWith(".merge_action", StringComparison.Ordinal);
        var minCount = intervention ? 1 : (int)Math.Max(1, approval.Rule.MinCount);
        return new AnswerCheck(Refusal(), approval, minCount);

        IResult? Refusal()
        {
            if (wait.Kind is "stalled" or "stuck")
                return Error(409, $"{wait.WaitId} is the run's status ({wait.Kind}), not a decision: no one answers it");
            // A recovery needs recover, and a grant grant_attempts as well.
            var needed = intervention ? access.RolesForKey(Overrides.Recover) : ApiApp.RolesToAnswer(services.Organisation.Policy, types, wait, team);
            if (access.Refuse(caller, scope, needed, intervention ? $"recover at {wait.DecisionType} (recover)"
                : $"answer {wait.DecisionType} (approval: {approval.Source})") is { } refused)
                return refused;
            if (intervention && choice == Overrides.GrantAttempts
                && access.Refuse(caller, scope, access.RolesForKey(Overrides.GrantAttempts),
                    $"grant attempts at {wait.DecisionType} (grant_attempts)") is { } refusedGrant)
                return refusedGrant;
            if (mergeAnyway && access.Refuse(caller, scope, access.RolesForKey(Overrides.MergeAnyway),
                $"merge without evidence at {wait.DecisionType} (merge_anyway)") is { } refusedMerge)
                return refusedMerge;
            if (mergeAnyway && caller.FromChat)
                return Error(403, "merging without evidence needs a person's reason, so it may not be answered from chat; answer it in the console or the CLI");
            if (caller.FromChat && !approval.Rule.FromChat)
                return Error(403, $"{wait.DecisionType} may not be answered from chat ({approval.Source}); answer it in the console or the CLI");
            if (minCount > 1 && caller.Groups is null && services.Installation.ApiAuth.Mode == "oidc")
                return Error(403, $"{wait.DecisionType} needs {minCount} people ({approval.Source}); " +
                    "answer it as yourself through the identity provider, not with the local token");
            return null;
        }
    }

    /// <summary>
    /// The decision types <see cref="CheckAnswer"/> needs for <paramref name="wait"/>, for answers and reads alike: none where
    /// the organisation's policy decides (an intervention, or a type with an organisation rule), else those of the libraries
    /// the run is locked to, so a library's source is not contacted. Null for a run with no lock, or whose locked
    /// libraries' decision types do not all load: without their approval rules the engine's looser default would
    /// decide. <paramref name="lockOf"/> gives the run's lock where it is already read.
    /// </summary>
    public async Task<IReadOnlyList<DecisionTypeItem>?> DecisionTypesAsync(RunRecord run, WaitRecord wait, CancellationToken ct,
        Func<RunRecord, Task<string?>>? lockOf = null)
    {
        if (wait.Kind == "intervention" || services.Organisation.Policy.RuleFor(wait.DecisionType) is not null)
            return [];
        if (await (lockOf?.Invoke(run) ?? plans.LockOfAsync(run, ct)) is not { } lockRef)
            return null;
        var (libraries, complete) = await plans.LockedLibrariesAsync(lockRef, new DiagnosticBag(), ct);
        return complete ? [.. libraries.DecisionTypes] : null;
    }

    /// <summary>The refusal where <see cref="DecisionTypesAsync"/> is null.</summary>
    public static IResult NoLibraryRules(RunRecord run, WaitRecord wait) =>
        Error(409, $"run {run.RunId} has no library lock that loads completely to say who may answer {wait.DecisionType}");

    /// <summary>
    /// A read's view of <see cref="CheckAnswer"/>: whether the caller may answer the wait now (it is open, its run is still
    /// going, and the rule allows the caller), and the rule's <c>min_count</c> whoever asks (1 where it is not known).
    /// </summary>
    public async Task<(bool CanAnswer, int MinCount)> MayAnswerAsync(Caller caller, RunRecord run, WaitRecord wait, CancellationToken ct,
        Func<RunRecord, Task<string?>>? lockOf = null)
    {
        if (!wait.Open || wait.Kind is "stalled" or "stuck" || await DecisionTypesAsync(run, wait, ct, lockOf) is not { } types)
            return (false, 1);
        var check = CheckAnswer(caller, run, wait, types, choice: null);
        return (check.Refusal is null && run.Status is "starting" or "running", check.MinCount);
    }

    /// <summary>
    /// Delivers an override, an answer or an abort as the run's <paramref name="update"/>, recorded before and after.
    /// <paramref name="record"/> is the record in a given state (<see cref="DeliveryStates"/>), with its result as
    /// text. Nothing is delivered unless the first, <c>sent</c>, can be written (503). Once delivered, the update has
    /// taken effect: its result is written whether or not the caller is still connected, and is the reply even if that
    /// write fails, which leaves the record at <c>sent</c> and is logged.
    /// </summary>
    public async Task<IResult> DeliverAndRecordAsync<TResponse>(string runId, string update, object args, Func<string, string, RecordBatch> record,
        Func<string, TResponse> response, CancellationToken ct)
    {
        var sent = await services.Records.AppendAsync(record(DeliveryStates.Sent, "sent"), ct);
        if (!sent.Ok)
            return NotRecorded(runId, sent.Error!);
        string state, result;
        IResult reply;
        try
        {
            result = (await services.Client.GetWorkflowHandle(runId).ExecuteUpdateAsync<AnswerReply>(update, [args])).Result;
            state = DeliveryStates.Delivered;
            reply = Results.Json(response(result), Json);
        }
        catch (Exception e) when (e is WorkflowUpdateFailedException or RpcException)
        {
            var message = e is RpcException ? $"run {runId} has ended or cannot take updates: {e.Message}" : e.InnerException?.Message ?? e.Message;
            state = DeliveryStates.Refused;
            result = "refused: " + message;
            reply = Error(409, message, e.InnerException is ApplicationFailureException { ErrorType: RunWorkflowNames.Unconfirmed } asks
                ? asks.Details.ElementAt<Impact>(0) : null);
        }

        var written = await services.Records.AppendAsync(record(state, result), CancellationToken.None);
        if (!written.Ok)
            logger.LogError("Run {Run}: the result of the {Update} update, {Result}, could not be recorded: {Reason}: {Message}",
                runId, update, result, written.Error!.Reason, written.Error.Message);
        return reply;
    }

    /// <summary>A 503 for a decision that could not be recorded, and so was not acted on; the store's own words are logged.</summary>
    public IResult NotRecorded(string runId, ProviderError error)
    {
        logger.LogError("Run {Run}: a record could not be written: {Reason}: {Message}", runId, error.Reason, error.Message);
        return Error(503, $"the record could not be written ({error.Reason}), so nothing was delivered to run {runId}; try again");
    }
}

/// <summary>
/// What <see cref="Decisions.CheckAnswer"/> found: the refusal, or null where the caller may answer; the approval rule
/// that applies and its <c>min_count</c>.
/// </summary>
sealed record AnswerCheck(IResult? Refusal, EffectiveApproval Approval, int MinCount);
