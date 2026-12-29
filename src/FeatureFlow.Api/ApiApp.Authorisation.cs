using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    sealed partial class Handlers
    {
        /// <summary>
        /// Whether the caller may answer the wait now, and if not the refusal; the one rule for the answer path and for
        /// <c>can_answer</c> on reads (docs/05 section 3.2). A gate, question, patch approval or breakpoint needs the approval
        /// rule's roles in the run's scope; an intervention the <c>recover</c> override's, and <c>grant_attempts</c>'s as well
        /// for a grant (<paramref name="choice"/>; reads pass none). Merging without evidence needs the <c>merge_anyway</c>
        /// override's roles as well as the rule's, and is not given from chat, whose buttons carry no reason. Then
        /// <c>from_chat</c>, and beside OIDC, a credential with
        /// no identity-provider groups (the local token) is not a person who can be counted among several for <c>min_count</c>
        /// (LOG 221). <c>stalled</c> and <c>stuck</c> are the engine's status, which no one answers.
        /// </summary>
        AnswerCheck CheckAnswer(Caller caller, RunRecord run, WaitRecord wait, IReadOnlyList<DecisionTypeItem> types, string? choice)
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
                // A recovery needs recover, and a grant grant_attempts as well (coordinator decision C7).
                var needed = intervention ? access.RolesForKey(Overrides.Recover) : RolesToAnswer(services.Organisation.Policy, types, wait, team);
                if (access.Refuse(caller, scope, needed, intervention ? $"recover at {wait.DecisionType} (recover)" : $"answer {wait.DecisionType} (approval: {approval.Source})") is { } refused)
                    return refused;
                if (intervention && choice == Overrides.GrantAttempts
                    && access.Refuse(caller, scope, access.RolesForKey(Overrides.GrantAttempts), $"grant attempts at {wait.DecisionType} (grant_attempts)") is { } refusedGrant)
                    return refusedGrant;
                if (mergeAnyway && access.Refuse(caller, scope, access.RolesForKey(Overrides.MergeAnyway), $"merge without evidence at {wait.DecisionType} (merge_anyway)") is { } refusedMerge)
                    return refusedMerge;
                if (mergeAnyway && caller.FromChat)
                    return Error(403, "merging without evidence needs a person's reason, so it may not be answered from chat; answer it in the console or the CLI");
                if (caller.FromChat && !approval.Rule.FromChat)
                    return Error(403, $"{wait.DecisionType} may not be answered from chat ({approval.Source}); answer it in the console or the CLI");
                if (minCount > 1 && caller.Groups is null && services.Installation.ApiAuth.Mode == "oidc")
                    return Error(403, $"{wait.DecisionType} needs {minCount} people ({approval.Source}); answer it as yourself through the identity provider, not with the local token");
                return null;
            }
        }

        /// <summary>
        /// The decision types <see cref="CheckAnswer"/> needs for <paramref name="wait"/>, for answers and reads alike: none where
        /// the organisation's policy decides (an intervention, or a type with an organisation rule), else those of the libraries
        /// the run is locked to, so a library's source is not contacted (docs/05 section 8). Null for a run with no lock,
        /// or whose locked libraries' decision types do not all load: without their approval rules the engine's looser default
        /// would decide. <paramref name="lockOf"/> gives the run's lock where it is already read.
        /// </summary>
        async Task<IReadOnlyList<DecisionTypeItem>?> DecisionTypesAsync(RunRecord run, WaitRecord wait, CancellationToken ct,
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
        static IResult NoLibraryRules(RunRecord run, WaitRecord wait) =>
            Error(409, $"run {run.RunId} has no library lock that loads completely to say who may answer {wait.DecisionType}");

        /// <summary>
        /// A read's view of <see cref="CheckAnswer"/>: whether the caller may answer the wait now (it is open, its run is still
        /// going, and the rule allows the caller), and the rule's <c>min_count</c> whoever asks (1 where it is not known).
        /// </summary>
        async Task<(bool CanAnswer, int MinCount)> MayAnswerAsync(Caller caller, RunRecord run, WaitRecord wait, CancellationToken ct,
            Func<RunRecord, Task<string?>>? lockOf = null)
        {
            if (!wait.Open || wait.Kind is "stalled" or "stuck" || await DecisionTypesAsync(run, wait, ct, lockOf) is not { } types)
                return (false, 1);
            var check = CheckAnswer(caller, run, wait, types, choice: null);
            return (check.Refusal is null && run.Status is "starting" or "running", check.MinCount);
        }
    }

    /// <summary>What <see cref="Handlers.CheckAnswer"/> found: the refusal, or null where the caller may answer; the approval rule that applies and its <c>min_count</c>.</summary>
    sealed record AnswerCheck(IResult? Refusal, EffectiveApproval Approval, int MinCount);
}
