using FeatureFlow.Api.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

/// <summary>A run's findings ledger, its children's included: every finding, and one with its history.</summary>
sealed class FindingEndpoints(ApiServices services, RunAccess access, PlanReading plans)
{
    public void Map(WebApplication app)
    {
        app.MapGet("/runs/{id}/findings", (HttpContext c, string id) => access.Guard(c, caller => FindingsAsync(c, caller, id)))
            .Described<FindingsResponse>("getFindings", 200, 404);
        app.MapGet("/runs/{id}/findings/{finding}", (HttpContext c, string id, string finding) =>
            access.Guard(c, caller => FindingAsync(c, caller, id, finding)))
            .Described<FindingDetail>("getFinding", 200, 404);
    }

    /// <summary>
    /// The run's findings ledger, as a person triaging it needs it: every finding of the run and its children, with its ledger
    /// id and state, whether it needs a person and who decided it, who raised it, and whether it may be marked fixed.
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

    /// <summary>
    /// A finding of the run's ledger (its children's included), as <see cref="FindingsAsync"/> shows it, and its
    /// history, oldest first.
    /// </summary>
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
}
