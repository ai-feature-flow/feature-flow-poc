using System.Text.Json;

namespace FeatureFlow.Providers.Abstractions;

/// <summary>
/// A tool call a hook reported, in the engine's terms (LOG 65): the runtime's tool name, its abstract tool class
/// (<see cref="ToolClass"/>), the file it names and the command it runs. A null class is a tool the runtime does not map.
/// </summary>
public sealed record ToolCall(string Tool, string? Class, string? Path = null, string? Command = null);

/// <summary>The abstract tool classes a role lists (LOG 65), and <see cref="Engine"/> for the engine's own MCP tools.</summary>
public static class ToolClass
{
    public const string Read = "read";
    public const string Search = "search";
    public const string Edit = "edit";
    public const string Shell = "shell";
    public const string Engine = "engine";
}

/// <summary>What the hook command prints and exits with: the runtime's own way of refusing a tool call.</summary>
public sealed record HookReply(int Exit, string? Output = null, string? Error = null);

/// <summary>
/// A runtime's side of the hooks (docs/02 section 4.1): it reads its CLI's hook input as a <see cref="ToolCall"/>, so
/// the engine's policy sees tool classes only, and says how its CLI is told a call is refused (LOG 444).
/// </summary>
public interface IAgentHooks
{
    ToolCall Classify(JsonElement hookInput);

    HookReply Deny(string reason);
}
