using FeatureFlow.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace FeatureFlow.Api;

/// <summary>The authenticators and people roles an installation configures (docs/07 section 2, <c>api.auth</c>).</summary>
public static class ApiAuthentication
{
    /// <summary>No sign-in under mode <c>none</c>; OIDC first, then the local token where it has a secret; the local token alone otherwise.</summary>
    public static IReadOnlyList<IAuthenticator> For(ApiAuthConfig auth, HttpClient? http = null) => auth.Mode switch
    {
        "none" => [new NoSignInAuthenticator()],
        "oidc" => auth.TokenRef is null ? [new OidcAuthenticator(auth, http)] : [new OidcAuthenticator(auth, http), new LocalTokenAuthenticator()],
        _ => [new LocalTokenAuthenticator()],
    };
}

/// <summary>
/// Mode <c>none</c> (docs/02 section 7, LOG 457): every request is the installation's <c>api.auth</c> actor with its roles,
/// whatever its <c>Authorization</c> header says. Safe only because the API then listens on loopback alone
/// (<see cref="ApiApp.RefuseUnlessLoopback"/>) and answers only requests that a page of another site cannot make
/// (<see cref="Refusal"/>, LOG 469).
/// </summary>
public sealed class NoSignInAuthenticator : IAuthenticator
{
    public Task<Caller?> AuthenticateAsync(HttpContext context, ApiServices services) =>
        Task.FromResult<Caller?>(new Caller(services.Installation.ApiAuth.Actor, services.Installation.ApiAuth.Roles));

    /// <summary>
    /// Why a request is refused under mode <c>none</c>, or null (LOG 469). With no credential to check, the API answers only
    /// what a program on this machine or the console's own pages send, never what a page of another site makes a browser send:
    /// <list type="bullet">
    /// <item>the connection reached a loopback address, whatever Kestrel bound (review R7);</item>
    /// <item><c>Host</c> names loopback, on any port (a browser sends the host it was asked for, so DNS rebinding
    /// names the attacker's; a port forward may change the port);</item>
    /// <item><c>Sec-Fetch-Site</c>, where sent, is <c>same-origin</c> or <c>none</c> (the console is same-origin; a
    /// <c>same-site</c> page is another local server);</item>
    /// <item>a request other than <c>GET</c> or <c>HEAD</c> says its body is JSON, which a browser sends to another origin
    /// only after a CORS preflight the API never grants. Every such route takes a JSON body.</item>
    /// </list>
    /// </summary>
    public static string? Refusal(HttpContext context)
    {
        const string Prefix = "api.auth.mode is none, so the API answers only requests from this machine: ";
        var request = context.Request;
        if (context.Connection.LocalIpAddress is not { } local || !System.Net.IPAddress.IsLoopback(local))
            return Prefix + $"the request reached '{context.Connection.LocalIpAddress}', which is not a loopback address";
        if (!ApiApp.IsLoopbackHost(request.Host.Host))
            return Prefix + $"its Host '{request.Host}' is not localhost, 127.0.0.0/8 or [::1]";
        if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site && site is not ("same-origin" or "none"))
            return Prefix + $"Sec-Fetch-Site is '{site}'; only the console's own pages may call it";
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !request.HasJsonContentType())
            return Prefix + $"a {request.Method} must have Content-Type application/json, not '{request.ContentType}'";
        return null;
    }
}

/// <summary>
/// OIDC bearer tokens (docs/02 section 7): the issuer's metadata and keys are discovered from
/// <c>{issuer}/.well-known/openid-configuration</c> and cached; a token must be signed by one of its keys, issued by the
/// configured issuer for the configured audience, and unexpired. The actor is the <c>actor_claim</c> claim and the groups
/// the <c>role_claim</c> claim; the organisation-wide roles come from the groups (docs/05 section 3.3). A token that is
/// not a JWT is left to the next authenticator; an invalid one is refused, never passed on as someone else. A token signed by
/// a key the cache lacks is refused and asks for a refresh, so later requests see a rotated key (LOG 220).
/// </summary>
public sealed class OidcAuthenticator : IAuthenticator
{
    readonly ApiAuthConfig settings;
    readonly ConfigurationManager<OpenIdConnectConfiguration> metadata;
    readonly JsonWebTokenHandler handler = new() { MapInboundClaims = false };

    public OidcAuthenticator(ApiAuthConfig settings, HttpClient? http = null)
    {
        this.settings = settings;
        var issuer = settings.Issuer ?? throw new ArgumentException("OIDC needs api.auth.issuer");
        var address = issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        var retriever = new HttpDocumentRetriever(http ?? new HttpClient()) { RequireHttps = new Uri(address).Scheme == Uri.UriSchemeHttps };
        metadata = new ConfigurationManager<OpenIdConnectConfiguration>(address, new OpenIdConnectConfigurationRetriever(), retriever);
    }

    public async Task<Caller?> AuthenticateAsync(HttpContext context, ApiServices services)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : "";
        if (!handler.CanReadToken(token))
            return null;
        var result = await ValidateAsync(token, context.RequestAborted);
        // A key the cached metadata lacks may be a rotated one: the next request reads the issuer's keys again (LOG 220).
        if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
            metadata.RequestRefresh();
        if (!result.IsValid)
            return null;

        var claims = result.ClaimsIdentity.Claims.ToList();
        var actor = claims.FirstOrDefault(c => c.Type == settings.ActorClaim)?.Value;
        if (string.IsNullOrWhiteSpace(actor) || actor == PeopleRoles.PolicyActor)
            return null;

        var groups = claims.Where(c => c.Type == settings.GroupsClaim).Select(c => c.Value).Distinct(StringComparer.Ordinal).ToList();
        return new Caller(actor, PeopleRoles.FromGroups(groups, services.Organisation, null), groups);
    }

    async Task<TokenValidationResult> ValidateAsync(string token, CancellationToken ct)
    {
        OpenIdConnectConfiguration discovered;
        try
        {
            discovered = await metadata.GetConfigurationAsync(ct);
        }
        catch (InvalidOperationException e)
        {
            return new TokenValidationResult { IsValid = false, Exception = e };
        }

        return await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            // The configured issuer, not the metadata's: a metadata document cannot name another.
            ValidIssuer = settings.Issuer,
            ValidAudience = settings.Audience,
            IssuerSigningKeys = discovered.SigningKeys,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        });
    }
}

/// <summary>
/// People roles in a run's scope (docs/05 section 3.3): from the caller's identity-provider groups, through the
/// organisation's <c>roles</c> and the run's team's; a credential with no groups (the local token) keeps its own roles.
/// Either way, held roles imply the roles below them (<see cref="PeopleRoles.Expand"/>).
/// </summary>
public sealed class OrganisationRoles(OrganisationConfig organisation) : IPeopleRoles
{
    public IReadOnlyList<string> RolesFor(Caller caller, RoleScope scope) => caller.Groups is null
        ? PeopleRoles.Expand(caller.Roles, organisation.Policy)
        : PeopleRoles.FromGroups(caller.Groups, organisation, scope.Team is { } team ? organisation.Teams.GetValueOrDefault(team) : null);
}
