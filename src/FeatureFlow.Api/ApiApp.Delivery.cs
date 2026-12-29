using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Providers.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Exceptions;
using static FeatureFlow.Api.ApiHttp;

namespace FeatureFlow.Api;

public static partial class ApiApp
{
    sealed partial class Handlers
    {
        /// <summary>
        /// Delivers an override, an answer or an abort as the run's <paramref name="update"/>, recorded before and after
        /// (LOG 203). <paramref name="record"/> is the record in a given state (<see cref="DeliveryStates"/>), with its result as text. Nothing is delivered unless the first,
        /// <c>sent</c>, can be written (503). Once delivered, the update has taken effect: its result is written whether or
        /// not the caller is still connected, and is the reply even if that write fails, which leaves the record at
        /// <c>sent</c> and is logged.
        /// </summary>
        async Task<IResult> DeliverAndRecordAsync<TResponse>(string runId, string update, object args, Func<string, string, RecordBatch> record,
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
                reply = Error(409, message, e.InnerException is ApplicationFailureException { ErrorType: RunWorkflowNames.Unconfirmed } asks ? asks.Details.ElementAt<Impact>(0) : null);
            }

            var written = await services.Records.AppendAsync(record(state, result), CancellationToken.None);
            if (!written.Ok)
                logger.LogError("Run {Run}: the result of the {Update} update, {Result}, could not be recorded: {Reason}: {Message}",
                    runId, update, result, written.Error!.Reason, written.Error.Message);
            return reply;
        }

        /// <summary>A 503 for a decision that could not be recorded, and so was not acted on; the store's own words are logged.</summary>
        IResult NotRecorded(string runId, ProviderError error)
        {
            logger.LogError("Run {Run}: a record could not be written: {Reason}: {Message}", runId, error.Reason, error.Message);
            return Error(503, $"the record could not be written ({error.Reason}), so nothing was delivered to run {runId}; try again");
        }
    }
}
