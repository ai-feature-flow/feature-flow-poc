using System.Text.Json;
using FeatureFlow.Api.Contracts;
using FeatureFlow.Interpreter.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FeatureFlow.Api;

/// <summary>What every route shares: the JSON it answers with, its refusals, reading its body, and its description in the OpenAPI document.</summary>
static class ApiHttp
{
    /// <summary>The API's JSON: snake_case, as the OpenAPI document describes it (LOG 388).</summary>
    public static readonly JsonSerializerOptions Json = ApiJson.Options;

    /// <summary>
    /// The JSON of what the API stores or reads beside the engine: the library lock, a session's workspace document, an
    /// answer as its record holds it. The engine's format, not the API's.
    /// </summary>
    public static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A route's description for the OpenAPI document: its operation id (the generated client's function name), its success
    /// response, and its refusals, each an <see cref="ErrorResponse"/>. Every guarded route may answer 401.
    /// </summary>
    public static RouteHandlerBuilder Described<TResponse>(this RouteHandlerBuilder route, string operationId, int status, params int[] refusals)
    {
        route.WithName(operationId).Tagged().Produces<TResponse>(status);
        foreach (var refusal in refusals.Prepend(StatusCodes.Status401Unauthorized).Distinct())
            route.Produces<ErrorResponse>(refusal);
        return route;
    }

    /// <summary>
    /// Tags a route with the host's name in the OpenAPI document, as every route is; untagged, it would be given the name of
    /// the class that maps it.
    /// </summary>
    public static RouteHandlerBuilder Tagged(this RouteHandlerBuilder route)
    {
        route.Add(b => b.Metadata.Add(new TagsAttribute(b.ApplicationServices.GetRequiredService<IHostEnvironment>().ApplicationName)));
        return route;
    }

    /// <summary>
    /// A route's request body, read by <see cref="BodyAsync{T}"/> inside the guard, declared for the document. It names
    /// no content type, so routing does not refuse a request (415) before the guard has authenticated it (LOG 407); the
    /// document then describes the body as JSON.
    /// </summary>
    public static RouteHandlerBuilder Taking<TRequest>(this RouteHandlerBuilder route) where TRequest : notnull =>
        route.WithMetadata(new JsonBody(typeof(TRequest)));

    sealed record JsonBody(Type RequestType) : Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata
    {
        public IReadOnlyList<string> ContentTypes => [];

        public bool IsOptional => false;
    }

    public static IResult Error(int status, string message, Impact? confirm = null) =>
        Results.Json(new ErrorResponse(message, Confirm: confirm is null ? null : new ImpactView(confirm.Skips, confirm.Cancels)), Json, statusCode: status);

    /// <summary>
    /// The request's body as <typeparamref name="T"/>, read after authentication (LOG 407), or a 400 naming what is
    /// wrong: not JSON, a required property missing or null, a value of the wrong type, or a property the record does not
    /// name (an <c>actor</c> included: the actor is the authenticated caller, F8).
    /// </summary>
    public static async Task<(T? Body, IResult? Refused)> BodyAsync<T>(HttpContext context) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, ApiJson.Requests, context.RequestAborted) is { } body
                ? (body, null)
                : (null, Error(400, "the body must be a JSON object"));
        }
        catch (JsonException e)
        {
            return (null, Error(400, $"the body is not a valid request: {e.Message}"));
        }
    }
}
