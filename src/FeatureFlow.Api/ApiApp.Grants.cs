using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    /// <summary>The roles that may be granted: never <c>admin</c>, so a grant cannot carry the right to grant.</summary>
    static readonly IReadOnlyList<string> GrantableRoles = [PeopleRoles.Viewer, PeopleRoles.Approver, PeopleRoles.Steerer];

    sealed partial class Handlers
    {
        /// <summary>
        /// <c>POST /runs/{id}/grants</c> (docs/05 section 3.4): an administrator gives a person a people role on one run, or
        /// withdraws it. Recorded among the run's overrides, and read back from there by every permission check.
        /// </summary>
        public void MapGrants(WebApplication app)
        {
            app.MapPost("/runs/{id}/grants", (HttpContext c, string id) => access.Guard(c, caller => GrantAsync(c, caller, id)))
                .Taking<GrantRequest>().Described<OverrideResponse>("grantRole", 200, 400, 403, 404, 409, 503);
        }

        public async Task<IResult> GrantAsync(HttpContext context, Caller caller, string id)
        {
            var ct = context.RequestAborted;
            var (body, malformed) = await BodyAsync<GrantRequest>(context);
            if (body is null)
                return malformed!;
            // A caller who does not view the run is told it does not exist, as on reads.
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            if (access.Refuse(caller, access.ScopeOf(run), [PeopleRoles.Admin], "grant or withdraw a role on a run") is { } refused)
                return refused;
            if (caller.FromChat)
                return Error(403, "a role may not be granted or withdrawn from chat; use the console or the CLI");
            if (!GrantableRoles.Contains(body.Role))
                return Error(400, $"role must be one of {string.Join(", ", GrantableRoles)}; {PeopleRoles.Admin} comes only from configuration");
            var person = body.Person.Trim();
            if (person.Length == 0)
                return Error(400, "person is required: the name the person's answers are recorded with");
            if (person == PeopleRoles.PolicyActor)
                return Error(400, $"'{person}' is the actor of automatic answers, not a person, and may not be granted a role (F8)");
            // Otherwise an administrator could undo policy.admin_includes_approver: false alone.
            if (person == caller.Actor && !body.Withdraw)
                return Error(403, $"{person} may not grant a role to themselves; another administrator can");
            if (Decisions.ReasonRefused(body.Reason, required: true) is { } refusedReason)
                return refusedReason;
            if (body.Withdraw && !(await access.GrantsToAsync(person, ct)).Contains(new RunGrant(id, body.Role)))
                return Error(409, $"{person} has no grant of {body.Role} on run {id} to withdraw");

            // The record is the grant: nothing is delivered to the run, whose workflow trusts the API's checks.
            var record = new OverrideRecord(id, "grant-" + Guid.NewGuid().ToString("N")[..12], RunAccess.GrantRole, caller.Actor, body.Reason, null,
                new Dictionary<string, string> { ["person"] = person, ["role"] = body.Role, ["set"] = body.Withdraw ? "false" : "true" },
                body.Withdraw ? "withdrawn" : "granted", DateTimeOffset.UtcNow, DeliveryStates.Delivered);
            var written = await services.Records.AppendAsync(new RecordBatch(Overrides: [record]), ct);
            return written.Ok ? Results.Json(new OverrideResponse(record.OverrideId, record.Result), Json) : decisions.NotRecorded(id, written.Error!);
        }
    }
}
