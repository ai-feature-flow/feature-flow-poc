using System.Text;
using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Model;
using FeatureFlow.Model.Yaml;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    sealed partial class Handlers
    {
        /// <summary>A run's artifacts: its index, an artifact's bytes, an artifact read as a document, and a transcript read as turns.</summary>
        public void MapArtifacts(WebApplication app)
        {
            app.MapGet("/runs/{id}/artifacts", (HttpContext c, string id) => access.Guard(c, caller => ListArtifactsAsync(c, caller, id)))
                .Described<ArtifactList>("listArtifacts", 200, 404);
            app.MapGet("/runs/{id}/artifacts/{reference}", (HttpContext c, string id, string reference) => access.Guard(c, caller => ArtifactAsync(c, caller, id, reference)))
                .WithName("getArtifact").Tagged().Produces<Stream>(200, "application/octet-stream").Produces<ErrorResponse>(401).Produces<ErrorResponse>(404);
            app.MapGet("/runs/{id}/artifacts/{reference}/document",
                    (HttpContext c, string id, string reference) => access.Guard(c, caller => ArtifactDocumentAsync(c, caller, id, reference)))
                .Described<ArtifactDocument>("getArtifactDocument", 200, 404, 415);
            app.MapGet("/runs/{id}/artifacts/{reference}/turns",
                    (HttpContext c, string id, string reference) => access.Guard(c, caller => ArtifactTurnsAsync(c, caller, id, reference)))
                .Described<TranscriptTurns>("getArtifactTurns", 200, 404, 415);
        }

        /// <summary>
        /// The run's own artifact index, in the order recorded, for a viewer of the run: declared artifacts, evidence, agent
        /// sessions' transcripts and prompts, and plan revisions (LOG 325 as amended by LOG 343 and 393). A child's are
        /// listed through the child, whose scope may differ.
        /// </summary>
        public async Task<IResult> ListArtifactsAsync(HttpContext context, Caller caller, string id)
        {
            if (await access.VisibleRunAsync(caller, id, context.RequestAborted) is null)
                return Error(404, $"no run {id}");
            var indexed = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, new Dictionary<string, string> { ["run_id"] = id }, context.RequestAborted)).Unwrap();
            return Results.Json(new ArtifactList(indexed.Where(a => a.RunId == id && !ArtifactNames.ForRestartOnly(a)).Select(RecordViews.ArtifactViewOf).ToList()), Json);
        }

        /// <summary>
        /// An artifact of the run, for a viewer of the run: one its own index holds (what its timeline shows, its transcripts
        /// and prompts), or one a wait of the run names as consumed, such as the parent's contract a child's gate ratifies
        /// (LOG 394). A child's own artifacts are read through the child, whose scope may differ (review R5, F1).
        /// </summary>
        public async Task<IResult> ArtifactAsync(HttpContext context, Caller caller, string id, string reference)
        {
            var ct = context.RequestAborted;
            var (_, refused) = await ReadableArtifactAsync(caller, id, reference, ct);
            if (refused is not null)
                return refused;
            var read = await services.Artifacts.GetAsync(new ArtifactRef(reference), ct);
            if (!read.Ok)
                return Error(404, $"artifact {reference} cannot be read: {read.Error!.Message}");
            // Saved, never shown: a browser that navigates to an artifact neither renders nor sniffs it (review R1).
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentDisposition = "attachment";
            return Results.Stream(read.Value!, "application/octet-stream");
        }

        /// <summary>
        /// An artifact of the run read as a document (A7), under the same rule as its bytes (<see cref="ArtifactAsync"/>): in the
        /// format its declared type gives where the run indexed it with one, else as its text shows (JSON, Markdown with front
        /// matter, or text). Bytes that are not UTF-8 text are 415: download them instead.
        /// </summary>
        public async Task<IResult> ArtifactDocumentAsync(HttpContext context, Caller caller, string id, string reference)
        {
            var ct = context.RequestAborted;
            var (run, text, refused) = await ReadableTextAsync(caller, id, reference, ct);
            if (refused is not null)
                return refused;
            var declared = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, new Dictionary<string, string> { ["run_id"] = id }, ct)).Unwrap()
                .LastOrDefault(a => a.Ref == reference && a.Type is not null)?.Type;
            return Results.Json(ArtifactDocuments.DocumentOf(text!, await FormatOfAsync(run!, declared, ct)), Json);
        }

        /// <summary>
        /// An agent session's transcript read as turns (console A4), under the same rule as its bytes (<see cref="ArtifactAsync"/>):
        /// one shape for every runtime, read here so the runtimes' formats stay out of the console (<see cref="Transcripts"/>).
        /// Text that holds no runtime's events is 415: read it as a document instead.
        /// </summary>
        public async Task<IResult> ArtifactTurnsAsync(HttpContext context, Caller caller, string id, string reference)
        {
            var (_, text, refused) = await ReadableTextAsync(caller, id, reference, context.RequestAborted);
            if (refused is not null)
                return refused;
            return Transcripts.Read(text!, services.TranscriptReaders) is { } turns
                ? Results.Json(turns, Json)
                : Error(415, $"artifact {reference} is not a transcript this API reads; read it as a document instead");
        }

        /// <summary>The run and the artifact's text, for a viewer of the run (<see cref="ReadableArtifactAsync"/>); 404 or, for bytes that are not text, 415.</summary>
        async Task<(RunRecord? Run, string? Text, IResult? Refused)> ReadableTextAsync(Caller caller, string id, string reference, CancellationToken ct)
        {
            var (run, refused) = await ReadableArtifactAsync(caller, id, reference, ct);
            if (refused is not null)
                return (null, null, refused);
            var read = await services.Artifacts.GetAsync(new ArtifactRef(reference), ct);
            if (!read.Ok)
                return (null, null, Error(404, $"artifact {reference} cannot be read: {read.Error!.Message}"));
            using var bytes = new MemoryStream();
            await using (var stream = read.Value!)
                await stream.CopyToAsync(bytes, ct);
            return ArtifactDocuments.TextOf(bytes.ToArray()) is { } text ? (run, text, null) : (null, null, Error(415, $"artifact {reference} is not text; download it instead"));
        }

        /// <summary>
        /// The run, if the caller views it and it holds the artifact: one its own index holds, or one a wait of the run names as
        /// consumed; else the 404.
        /// </summary>
        async Task<(RunRecord? Run, IResult? Refused)> ReadableArtifactAsync(Caller caller, string id, string reference, CancellationToken ct)
        {
            var p = new Dictionary<string, string> { ["run_id"] = id };
            if (await access.VisibleRunAsync(caller, id, ct) is not { } run)
                return (null, Error(404, $"no run {id}"));
            var indexed = (await services.Records.QueryAsync<ArtifactRecord>(Queries.Artifacts, p, ct)).Unwrap();
            if (!indexed.Any(a => a.RunId == id && a.Ref == reference)
                && !(await services.Records.QueryAsync<WaitRecord>(Queries.Waits, p, ct)).Unwrap().Any(w => w.Consumed?.Any(c => c.Ref == reference) == true))
                return (null, Error(404, $"no artifact {reference} in run {id}"));
            return (run, null);
        }

        /// <summary>
        /// The format of the artifact type <paramref name="declared"/> names (<c>yaml</c>, <c>json</c> or <c>markdown</c>), as the
        /// libraries the run locked define it; null when there is no type, or the run's libraries do not have it.
        /// </summary>
        async Task<string?> FormatOfAsync(RunRecord run, string? declared, CancellationToken ct)
        {
            if (declared is null || LibraryReference.TryParse(declared) is not { Type: "artifact_types" } type || await LockOfAsync(run, ct) is not { } lockRef)
                return null;
            var (libraries, _) = await LockedLibrariesAsync(lockRef, new DiagnosticBag(), ct);
            return libraries.Resolve(type)?.ArtifactType(type.Name)?.Format;
        }
    }
}
