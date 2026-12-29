using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

/// <summary>
/// Who is calling, the run asked for, and what the caller may see and do there: authentication, and people roles in a run's scope
/// (docs/05 section 3). Every route's permission checks come here.
/// </summary>
sealed class RunAccess(ApiServices services, ILogger logger)
{
    /// <summary>
    /// The key a grant or withdrawal is recorded with. It is not in the override catalogue (<see cref="Overrides"/>), whose
    /// roles <c>policy.overrides</c> may change: only an administrator grants.
    /// </summary>
    public const string GrantRole = "grant_role";

    static readonly IReadOnlyList<IAuthenticator> LocalToken = [new LocalTokenAuthenticator()];

    /// <summary>
    /// Authenticates the request with the first authenticator that accepts its credential, then handles it as that caller.
    /// Under mode <c>none</c> a request a page of another site could have made is refused with 403 first (LOG 469).
    /// </summary>
    public async Task<IResult> Guard(HttpContext context, Func<Caller, Task<IResult>> handle)
    {
        Caller? caller = null;
        foreach (var authenticator in services.Authenticators.Count > 0 ? services.Authenticators : LocalToken)
        {
            if (authenticator is NoSignInAuthenticator && NoSignInAuthenticator.Refusal(context) is { } refused)
                return Error(403, refused);
            if ((caller = await authenticator.AuthenticateAsync(context, services)) is not null)
                break;
        }
        if (caller is null)
            return Error(401, "unauthenticated");
        try
        {
            return await handle(await WithGrantsAsync(caller, context.RequestAborted));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The detail goes to the log, never to the caller.
            logger.LogError(e, "{Method} {Path} failed", context.Request.Method, context.Request.Path);
            return Error(500, "internal error; the API's log has the detail");
        }
    }

    public async Task<RunRecord?> RunAsync(string id, CancellationToken ct) =>
        (await services.Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap().FirstOrDefault();

    /// <summary>The run, if the caller is a viewer in its scope; null otherwise, so every read of a run refuses alike (404).</summary>
    public async Task<RunRecord?> VisibleRunAsync(Caller caller, string id, CancellationToken ct)
    {
        var run = (await services.Records.QueryAsync<RunRecord>(Queries.Run, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap().FirstOrDefault();
        return run is not null && RolesIn(caller, ScopeOf(run)).Contains(PeopleRoles.Viewer) ? run : null;
    }

    /// <summary>A run's pull requests as links, as the run last read them.</summary>
    public async Task<IReadOnlyList<PullRequestLink>> PullRequestLinksAsync(string runId, CancellationToken ct) =>
        (await services.Records.QueryAsync<PullRequestRecord>(Queries.PullRequests, new Dictionary<string, string> { ["run_id"] = runId }, ct)).Unwrap()
        .Select(RecordViews.PullRequestLinkOf).ToList();

    /// <summary>Whether a run is going: it may have current steps and waits that need someone.</summary>
    public static bool Active(RunRecord r) => r.Status is "starting" or "running";

    /// <summary>A run's scope for people roles (docs/05 section 3.3): its repositories and the team that owns one of them.</summary>
    public RoleScope ScopeOf(IReadOnlyList<string> repositories, string? runId = null) => new(Approval.TeamFor(services.Organisation, repositories)?.Name, repositories, runId);

    /// <summary>The scope of a run that exists, where roles granted on it count too.</summary>
    public RoleScope ScopeOf(RunRecord run) => ScopeOf(run.Repositories, run.RunId);

    /// <summary>
    /// The caller's people roles in a scope, read from the current configuration on every request (docs/05 section 8), with
    /// those an administrator granted it on the scope's run (docs/05 section 3.4). Every permission check reads them here.
    /// </summary>
    public IReadOnlyList<string> RolesIn(Caller caller, RoleScope scope) => PeopleRoles.Expand(
        services.PeopleRoles.RolesFor(caller, scope).Concat(caller.Grants.Where(g => g.RunId == scope.RunId).Select(g => g.Role)), services.Organisation.Policy);

    /// <summary>The caller with the roles granted to it by name on single runs, read now.</summary>
    public async Task<Caller> WithGrantsAsync(Caller caller, CancellationToken ct) => caller with { Grants = await GrantsToAsync(caller.Actor, ct) };

    /// <summary>The roles a person is granted on single runs: the last grant or withdrawal of a role on a run decides.</summary>
    public async Task<IReadOnlyList<RunGrant>> GrantsToAsync(string person, CancellationToken ct) =>
        (await services.Records.QueryAsync<OverrideRecord>(Queries.OverridesByKey, new Dictionary<string, string> { ["key"] = GrantRole }, ct)).Unwrap()
        .Where(o => o.Change["person"] == person)
        .GroupBy(o => new RunGrant(o.RunId, o.Change["role"])).Where(g => g.Last().Change["set"] == "true").Select(g => g.Key).ToList();

    public TeamConfig? TeamOf(RoleScope scope) => scope.Team is { } team ? services.Organisation.Teams.GetValueOrDefault(team) : null;

    /// <summary>Null when the caller holds one of <paramref name="needed"/> in the scope; else the refusal, naming what was refused and why.</summary>
    public IResult? Refuse(Caller caller, RoleScope scope, IReadOnlyList<string> needed, string what) =>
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
    public string? WhyNotUse(Caller caller, RoleScope scope, string key) => WhyNot(caller, scope, RolesForKey(key), $"use the {key} override");

    /// <summary>The roles that may use a run-time override key, read now: <c>policy.overrides</c>, else the catalogue's default.</summary>
    public IReadOnlyList<string> RolesForKey(string key) => Overrides.RolesFor(key, services.Organisation.Policy.Overrides);

    /// <summary>The variants of <paramref name="key"/> (<c>skip_protected</c>, <c>grant_attempts_beyond</c>) the caller also holds in the scope.</summary>
    public IReadOnlyList<string> VariantsHeld(Caller caller, RoleScope scope, string key)
    {
        var roles = RolesIn(caller, scope);
        return Overrides.Variants.GetValueOrDefault(key, []).Where(v => RolesForKey(v).Intersect(roles).Any()).ToList();
    }

    /// <summary>
    /// Null when the caller may confirm that protected steps are left unrun: none are, or they may skip a protected step,
    /// which needs <c>skip</c> and <c>skip_protected</c>; else the refusal. Every action that takes <paramref name="skips"/> asks this.
    /// </summary>
    public IResult? RefuseSkips(Caller caller, RoleScope scope, IReadOnlyList<string>? skips) =>
        skips is not { Count: > 0 } ? null
        : new[] { Overrides.Skip, Overrides.SkipProtected }
            .Select(key => Refuse(caller, scope, RolesForKey(key), $"leave protected steps unrun ({key})")).FirstOrDefault(r => r is not null);
}
