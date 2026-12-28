using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.CopilotCli;

/// <summary>Copilot CLI's JSON-lines session events (<c>copilot --output-format json</c>).</summary>
public sealed class CopilotReader(bool live = false) : TranscriptReader(live)
{
    /// <summary>Events read for nothing: turn and call boundaries, streamed tool arguments, partial output, session housekeeping.</summary>
    static readonly HashSet<string> Passed =
    [
        "assistant.turn_start", "assistant.turn_end", "assistant.message_start", "assistant.tool_call_delta", "assistant.idle",
        "tool.execution_partial_result", "model.call_finished", "model.call_final_result", "instruction.update", "prompt_cache_break",
        "session.info", "session.tools_updated", "session.background_tasks_changed", "session.mcp_server_status_changed",
        "session.mcp_server_tools_loaded", "session.mcp_servers_loaded",
    ];

    readonly Dictionary<string, string> summaries = [];

    protected override string Runtime => CopilotCliRuntime.KindName;

    /// <summary>Copilot's event types are dotted (<c>user.message</c>).</summary>
    protected override bool Knows(string type) => type.Contains('.', StringComparison.Ordinal);

    protected override void Read(JsonObject record)
    {
        var at = At(record);
        var type = TypeOf(record);
        var data = record["data"] as JsonObject;
        Model ??= Text(data?["model"]);
        switch (type)
        {
            case "user.message":
                Add(AgentTurnKind.Prompt, at, Text(data?["content"]));
                break;
            case "assistant.message_delta":
                Append(AgentTurnKind.Message, Text(data?["messageId"]), at, Text(data?["deltaContent"]));
                break;
            case "assistant.message":
                Complete(AgentTurnKind.Message, Text(data?["messageId"]), at, Text(data?["content"]));
                foreach (var request in (data?["toolRequests"] as JsonArray ?? []).OfType<JsonObject>())
                    if (Text(request["toolCallId"]) is { } id && Text(request["intentionSummary"]) is { } summary)
                        summaries[id] = summary;
                break;
            case "assistant.reasoning_delta":
                Append(AgentTurnKind.Reasoning, Text(data?["reasoningId"]), at, Text(data?["deltaContent"]));
                break;
            case "assistant.reasoning":
                Complete(AgentTurnKind.Reasoning, Text(data?["reasoningId"]), at, Text(data?["content"]));
                break;
            case "tool.execution_start" when Text(data?["toolCallId"]) is { } id:
                ToolStarted(new Turn(AgentTurnKind.Tool, at, null)
                {
                    Name = Text(data?["toolName"]),
                    Summary = (summaries.Remove(id, out var intention) ? intention : null) ?? Text(data?["arguments"]?["description"]),
                    Arguments = Pretty(data?["arguments"]),
                }, id);
                break;
            case "tool.shell_output":
                ShellOutput(Find(Text(data?["toolCallId"])), Text(data?["text"]));
                break;
            case "tool.execution_complete":
                var callId = Text(data?["toolCallId"]);
                var tool = Find(callId) ?? Add(AgentTurnKind.Tool, at, null);
                tool.Output = Text(data?["result"]?["content"]) ?? Text(data?["error"]?["message"]) ?? tool.Output;
                tool.Failed = Flag(data?["success"]) == false || Number(data?["shellExecution"]?["exitCode"]) is not (null or 0);
                ToolFinished(tool, callId, at);
                break;
            case "model.call_start":
                ModelCalls++;
                break;
            case "session.usage_checkpoint":
                // Totals so far: the last checkpoint holds the session's.
                var models = (data?["accountingSnapshot"]?["modelMetrics"] as JsonObject)?.Select(m => m.Value?["usage"]).ToList() ?? [];
                InputTokens = models.Sum(u => Number(u?["inputTokens"]) ?? 0);
                OutputTokens = models.Sum(u => Number(u?["outputTokens"]) ?? 0);
                break;
            case "session.warning":
                Add(AgentTurnKind.Notice, at, Text(data?["message"]));
                Said(AgentTurnKind.Notice, at, Text(data?["message"]));
                break;
            case "session.error":
                var error = Text(data?["message"]) ?? "session error";
                Add(AgentTurnKind.Error, at, error).Failed = true;
                Said(AgentTurnKind.Error, at, error);
                break;
            case "result":
                DurationMs = Number(record["usage"]?["sessionDurationMs"]);
                Add(AgentTurnKind.Result, at, null).Failed = Number(record["exitCode"]) is not (null or 0);
                break;
            case { } known when Passed.Contains(known):
                break;
            default:
                Unread(type ?? "(no type)");
                break;
        }
    }
}
