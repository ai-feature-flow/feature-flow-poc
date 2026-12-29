using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace FeatureFlow.Providers.ClaudeCode;

/// <summary>Claude Code's stream-json (<c>claude -p --output-format stream-json --verbose</c>).</summary>
public sealed class ClaudeReader(bool live = false) : TranscriptReader(live)
{
    readonly HashSet<string> messages = [];

    protected override string Runtime => ClaudeCodeRuntime.KindName;

    /// <summary>Claude Code's event types are single words.</summary>
    protected override bool Knows(string type) => type is "system" or "assistant" or "user";

    protected override void Read(JsonObject record)
    {
        var at = At(record);
        var type = TypeOf(record);
        switch (type)
        {
            case "system":
                Model ??= Text(record["model"]);
                break;
            case "assistant":
                var message = record["message"];
                Model ??= Text(message?["model"]);
                if (Text(message?["id"]) is { } id && messages.Add(id))
                    ModelCalls++;
                foreach (var block in (message?["content"] as JsonArray ?? []).OfType<JsonObject>())
                    switch (Text(block["type"]))
                    {
                        case "text":
                            Add(AgentTurnKind.Message, at, Text(block["text"]));
                            Said(AgentTurnKind.Message, at, Text(block["text"]));
                            break;
                        case "thinking":
                            Add(AgentTurnKind.Reasoning, at, Text(block["thinking"]));
                            Said(AgentTurnKind.Reasoning, at, Text(block["thinking"]));
                            break;
                        case "tool_use" when Text(block["id"]) is { } toolId:
                            ToolStarted(new Turn(AgentTurnKind.Tool, at, null)
                            {
                                Name = Text(block["name"]),
                                Summary = Text(block["input"]?["description"]),
                                Arguments = Pretty(block["input"]),
                            }, toolId);
                            break;
                        case var other:
                            Unread($"assistant.{other}");
                            break;
                    }
                break;
            case "user":
                var content = record["message"]?["content"];
                if (Text(content) is { } prompt)
                    Add(AgentTurnKind.Prompt, at, prompt);
                foreach (var block in (content as JsonArray ?? []).OfType<JsonObject>())
                    switch (Text(block["type"]))
                    {
                        case "tool_result":
                            var callId = Text(block["tool_use_id"]);
                            var tool = Find(callId) ?? Add(AgentTurnKind.Tool, at, null);
                            tool.Output = ResultText(block["content"]);
                            tool.Failed = Flag(block["is_error"]) == true;
                            ToolFinished(tool, callId, at);
                            break;
                        case "text":
                            Add(AgentTurnKind.Prompt, at, Text(block["text"]));
                            break;
                        case var other:
                            Unread($"user.{other}");
                            break;
                    }
                break;
            case "result":
                DurationMs = Number(record["duration_ms"]);
                var usage = record["usage"];
                InputTokens = (Number(usage?["input_tokens"]) ?? 0) + (Number(usage?["cache_creation_input_tokens"]) ?? 0)
                    + (Number(usage?["cache_read_input_tokens"]) ?? 0);
                OutputTokens = Number(usage?["output_tokens"]);
                Add(AgentTurnKind.Result, at, Text(record["result"]) ?? Text(record["api_error"])).Failed = Flag(record["is_error"]) == true;
                break;
            case "stream_event":
                // Partial messages: the assistant record that follows carries the whole.
                break;
            default:
                Unread(type ?? "(no type)");
                break;
        }
    }

    /// <summary>A tool result's content: text, or a list of blocks whose text parts are joined.</summary>
    static string? ResultText(JsonNode? content) => Text(content)
        ?? (content is JsonArray parts ? string.Join("\n", parts.OfType<JsonObject>().Select(p => Text(p["text"])).OfType<string>()) : null);
}
