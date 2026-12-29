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
        /// <summary>A run's scope for people roles (docs/05 section 3.3): its repositories and the team that owns one of them.</summary>
        RoleScope ScopeOf(IReadOnlyList<string> repositories, string? runId = null) => new(Approval.TeamFor(services.Organisation, repositories)?.Name, repositories, runId);

        /// <summary>The scope of a run that exists, where roles granted on it count too.</summary>
        RoleScope ScopeOf(RunRecord run) => ScopeOf(run.Repositories, run.RunId);

        /// <summary>
        /// The caller's people roles in a scope, read from the current configuration on every request (docs/05 section 8), with
        /// those an administrator granted it on the scope's run (docs/05 section 3.4). Every permission check reads them here.
        /// </summary>
        IReadOnlyList<string> RolesIn(Caller caller, RoleScope scope) => PeopleRoles.Expand(
            services.PeopleRoles.RolesFor(caller, scope).Concat(caller.Grants.Where(g => g.RunId == scope.RunId).Select(g => g.Role)), services.Organisation.Policy);

        /// <summary>The caller with the roles granted to it by name on single runs, read now.</summary>
        async Task<Caller> WithGrantsAsync(Caller caller, CancellationToken ct) => caller with { Grants = await GrantsToAsync(caller.Actor, ct) };

        /// <summary>The roles a person is granted on single runs: the last grant or withdrawal of a role on a run decides.</summary>
        async Task<IReadOnlyList<RunGrant>> GrantsToAsync(string person, CancellationToken ct) =>
            (await services.Records.QueryAsync<OverrideRecord>(Queries.OverridesByKey, new Dictionary<string, string> { ["key"] = GrantRole }, ct)).Unwrap()
            .Where(o => o.Change["person"] == person)
            .GroupBy(o => new RunGrant(o.RunId, o.Change["role"])).Where(g => g.Last().Change["set"] == "true").Select(g => g.Key).ToList();

        TeamConfig? TeamOf(RoleScope scope) => scope.Team is { } team ? services.Organisation.Teams.GetValueOrDefault(team) : null;

        async Task<RunRecord?> RunAsync(string id, CancellationToken ct) =>
            (await services.Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap().FirstOrDefault();

        /// <summary>Null when the caller holds one of <paramref name="needed"/> in the scope; else the refusal, naming what was refused and why.</summary>
        IResult? Refuse(Caller caller, RoleScope scope, IReadOnlyList<string> needed, string what) =>
            WhyNot(caller, scope, needed, what) is { } why ? Error(403, why) : null;

        /// <summary>As <see cref="Refuse"/>, the refusal's words alone.</summary>
        string? WhyNot(Caller caller, RoleScope scope, IReadOnlyList<string> needed, string what)
        {
            if (caller.Actor == PeopleRoles.PolicyActor)
                return $"'{PeopleRoles.PolicyActor}' is the actor of automatic answers and may not act as a person (F8)";
            return needed.Intersect(RolesIn(caller, scope)).Any()
                ? null
                : $"{caller.Actor} may not {what}: it needs one of the roles {string.Join(", ", needed)}";
        }

        /// <summary>Why the caller may not use a run-time override key in the scope, or null when it may.</summary>
        string? WhyNotUse(Caller caller, RoleScope scope, string key) => WhyNot(caller, scope, RolesForKey(key), $"use the {key} override");

        /// <summary>The roles that may use a run-time override key, read now: <c>policy.overrides</c>, else the catalogue's default.</summary>
        IReadOnlyList<string> RolesForKey(string key) => Overrides.RolesFor(key, services.Organisation.Policy.Overrides);

        /// <summary>The variants of <paramref name="key"/> (<c>skip_protected</c>, <c>grant_attempts_beyond</c>) the caller also holds in the scope.</summary>
        IReadOnlyList<string> VariantsHeld(Caller caller, RoleScope scope, string key)
        {
            var roles = RolesIn(caller, scope);
            return Overrides.Variants.GetValueOrDefault(key, []).Where(v => RolesForKey(v).Intersect(roles).Any()).ToList();
        }

        /// <summary>
        /// Null when the caller may confirm that protected steps are left unrun: none are, or they may skip a protected step,
        /// which needs <c>skip</c> and <c>skip_protected</c>; else the refusal. Every action that takes <paramref name="skips"/> asks this.
        /// </summary>
        IResult? RefuseSkips(Caller caller, RoleScope scope, IReadOnlyList<string>? skips) =>
            skips is not { Count: > 0 } ? null
            : new[] { Overrides.Skip, Overrides.SkipProtected }
                .Select(key => Refuse(caller, scope, RolesForKey(key), $"leave protected steps unrun ({key})")).FirstOrDefault(r => r is not null);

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
            var scope = ScopeOf(run);
            var team = TeamOf(scope);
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
                var needed = intervention ? RolesForKey(Overrides.Recover) : RolesToAnswer(services.Organisation.Policy, types, wait, team);
                if (Refuse(caller, scope, needed, intervention ? $"recover at {wait.DecisionType} (recover)" : $"answer {wait.DecisionType} (approval: {approval.Source})") is { } refused)
                    return refused;
                if (intervention && choice == Overrides.GrantAttempts
                    && Refuse(caller, scope, RolesForKey(Overrides.GrantAttempts), $"grant attempts at {wait.DecisionType} (grant_attempts)") is { } refusedGrant)
                    return refusedGrant;
                if (mergeAnyway && Refuse(caller, scope, RolesForKey(Overrides.MergeAnyway), $"merge without evidence at {wait.DecisionType} (merge_anyway)") is { } refusedMerge)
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
            if (await (lockOf?.Invoke(run) ?? LockOfAsync(run, ct)) is not { } lockRef)
                return null;
            var (libraries, complete) = await LockedLibrariesAsync(lockRef, new DiagnosticBag(), ct);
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
