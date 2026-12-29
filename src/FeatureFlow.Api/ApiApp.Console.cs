using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Validation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;
using Step = FeatureFlow.Model.Plans.Step;
using StepForm = FeatureFlow.Api.Contracts.StepForm;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    /// <summary>
    /// The console's files by path under /console/, read once from the assembly. MSBuild names a resource in a folder with the
    /// build machine's separator, so a name is read with either.
    /// </summary>
    static readonly Lazy<Dictionary<string, byte[]>> ConsoleFiles = new(() =>
    {
        var assembly = typeof(ApiApp).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("console/", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            files[name["console/".Length..].Replace('\\', '/')] = bytes.ToArray();
        }

        return files;
    });

    static IResult ConsoleFile(string path, string cacheControl)
    {
        if (ConsoleFiles.Value.Count == 0)
            return Results.Json(new ErrorResponse("this build has no console"), Json, statusCode: StatusCodes.Status404NotFound);
        return ConsoleFiles.Value.TryGetValue(path, out var content)
            ? new ConsoleResult(content, ContentTypeOf(path), cacheControl)
            : Results.Json(new ErrorResponse($"the console has no file {path}"), Json, statusCode: StatusCodes.Status404NotFound);
    }

    static string ContentTypeOf(string path) => Path.GetExtension(path) switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// A console file, with headers that keep it to its own origin: no framing, no inline script or style, nothing loaded
    /// from elsewhere, and Trusted Types, so a string assigned to a markup sink such as <c>innerHTML</c> throws (LOG 455).
    /// </summary>
    sealed class ConsoleResult(byte[] content, string contentType, string cacheControl) : IResult
    {
        public const string Policy = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; " +
                                     "require-trusted-types-for 'script'; trusted-types 'none'";

        public async Task ExecuteAsync(HttpContext context)
        {
            context.Response.ContentType = contentType;
            context.Response.ContentLength = content.Length;
            context.Response.Headers.ContentSecurityPolicy = Policy;
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.CacheControl = cacheControl;
            await context.Response.Body.WriteAsync(content, context.RequestAborted);
        }
    }

    sealed partial class Handlers
    {
        /// <summary>
        /// The console (docs/12 section 4, A4): the single-page application built from src/FeatureFlow.Console and embedded as
        /// <c>console/&lt;path&gt;</c> (LOG 453). It holds no data and reads everything through the API with the person's own
        /// credential, so authentication and authorisation are the API's (LOG 229). Its index is always revalidated, so a deploy
        /// is picked up at once; its assets are named by their hash, so they are kept for a year (LOG 454). The run's plan
        /// route, which the console reads, is mapped here too, with <c>?proposed=</c> for a patch approval's plan (A8).
        /// </summary>
        public void MapConsole(WebApplication app)
        {
            app.MapGet("/console", () => ConsoleFile("index.html", "no-cache")).ExcludeFromDescription();
            app.MapGet("/console/assets/{**file}", (string file) => ConsoleFile($"assets/{file}", "public, max-age=31536000, immutable"))
                .ExcludeFromDescription();
            app.MapGet("/runs/{id}/plan", (HttpContext c, string id, string? proposed, string? staged) => access.Guard(c, caller => PlanAsync(c, caller, id, proposed, staged)))
                .Described<PlanView>("getRunPlan", 200, 400, 404, 409).Produces(StatusCodes.Status204NoContent);
        }

        /// <summary>
        /// A run's current plan revision (G11; LOG 404): the latest revision the run indexed, rebuilt with the libraries
        /// locked when its root run started, as its readable form (docs/09 section 4.4) and as data, each step with its status
        /// from the run's timeline and open waits, whether a breakpoint is set on it, and the outcome it is skipped with; and its
        /// groups, counters and child runs (A2). A run that has indexed no revision yet answers 204: it has no plan to show,
        /// which is not a refusal (LOG 493). With <paramref name="proposed"/> naming an open patch approval, the plan as it would
        /// be with the patch applied, as the next revision, each step that differs marked (A8); 404 for no such wait, 409 when
        /// the patch does not load. With <paramref name="staged"/> naming a step, the plan as the patch its agent has staged
        /// would make it (<see cref="StagedPlanAsync"/>). Both at once is 400: they are two different plans.
        /// </summary>
        public async Task<IResult> PlanAsync(HttpContext context, Caller caller, string id, string? proposed, string? staged)
        {
            var ct = context.RequestAborted;
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return Error(404, $"no run {id}");
            if (proposed is not null && staged is not null)
                return Error(400, "give proposed or staged, not both: each is a plan of its own");
            var (loaded, refusal) = await plans.LoadPlanAsync(run, revision: null, extraPatch: null, ct);
            if (refusal is { Status: 204 })
                return Results.NoContent();
            if (refusal is not null)
                return Error(refusal.Status, refusal.Message);
            var state = await plans.RunStateAsync(id, ct);
            if (staged is not null)
                return await StagedPlanAsync(run, staged, loaded!, state, ct);
            if (proposed is null)
                return Results.Json(PlanReading.PlanViewOf(id, loaded!, state), Json);
            if (state.OpenWaits.FirstOrDefault(w => w.WaitId == proposed && w.Patch is not null) is not { Patch: { } patch })
                return Error(404, $"run {id} has no open patch approval {proposed}");
            var (next, notLoaded) = await plans.LoadPlanAsync(run, revision: null, extraPatch: patch.Document, ct);
            return notLoaded is not null
                ? Error(409, $"the patch of {proposed} does not apply: {notLoaded.Message}")
                : Results.Json(PlanReading.PlanViewOf(id, next!, state, current: loaded, revision: loaded!.Source.Revision + 1), Json);
        }

        /// <summary>
        /// The plan as the patch the step's agent has staged would make it (A8), marked against the current plan as a proposed
        /// one is: the step's latest execution must still run and its staged patch target this run (<c>self</c>), else 404; 409
        /// when the patch does not apply.
        /// </summary>
        async Task<IResult> StagedPlanAsync(RunRecord run, string step, LoadedPlan current, PlanReading.RunState state, CancellationToken ct)
        {
            var latest = StepExecutions.RunsOf(state.Timeline, step).LastOrDefault();
            var events = latest is { EndedAt: null }
                ? (await services.Records.QueryAsync<AgentEventRecord>(Queries.AgentEvents,
                    new Dictionary<string, string> { ["step_key"] = $"{run.RunId}/{step}/{latest.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)}" }, ct)).Unwrap()
                : [];
            if (latest is null || StepExecutions.StagedOf(latest.Number, events) is not { Target: "self" } patch)
                return Error(404, $"step {step} of run {run.RunId} has no plan change staged for this run");
            var (next, notLoaded) = await plans.LoadPlanAsync(run, revision: null, extraPatch: patch.Patch, ct);
            return notLoaded is not null
                ? Error(409, $"the patch staged by {step} does not apply: {notLoaded.Message}")
                : Results.Json(PlanReading.PlanViewOf(run.RunId, next!, state, current: current, revision: current.Source.Revision + 1), Json);
        }
    }
}
