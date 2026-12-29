namespace FeatureFlow.Providers.Abstractions;

/// <summary>
/// What a turn is: the prompt, a message from the agent, its reasoning, a tool call, a notice or error from the
/// runtime, or the session's result.
/// </summary>
public enum AgentTurnKind
{
    Prompt,
    Message,
    Reasoning,
    Tool,
    Notice,
    Error,
    Result,
}

/// <summary>A tool call: the tool's name, the agent's summary of it, its arguments as indented JSON text, and its result or output as text.</summary>
public sealed record AgentTool(string Name, string? Summary, string? Arguments, string? Output);

/// <summary>
/// One turn: its kind, when it happened (null where the runtime records no times), its text, the tool call for a tool
/// turn, and whether it failed.
/// </summary>
public sealed record AgentTurn(AgentTurnKind Kind, DateTimeOffset? At, string? Text, AgentTool? Tool, bool Failed);

/// <summary>An event type a transcript holds that is not shown, and how many; unreadable lines are counted as <c>(unreadable line)</c>.</summary>
public sealed record AgentUnread(string Type, int Count);

/// <summary>
/// A session's transcript as turns: the runtime's provider kind, the model, when it started, how long it took, its tool and model calls, the
/// tokens it used (input counting cached input), its turns in order, and the event types not shown.
/// </summary>
public sealed record AgentTurns(
    string Runtime,
    string? Model,
    DateTimeOffset? Started,
    long? DurationMs,
    int ToolCalls,
    int ModelCalls,
    long? InputTokens,
    long? OutputTokens,
    IReadOnlyList<AgentTurn> Turns,
    IReadOnlyList<AgentUnread> Unread);

/// <summary>
/// One completed event of a running session (an <see cref="ActivityKinds"/> kind), its text and detail capped:
/// <see cref="Sequence"/> is its place among the session's entries from the start of its output, so reading the output
/// again numbers it the same. <see cref="Text"/> is a message, reasoning, notice or a tool call's summary; <see cref="Detail"/>
/// a tool call's arguments or the tail of its output.
/// </summary>
public sealed record ActivityEntry(int Sequence, string Kind, string? CallId, string? Name, string? Text, string? Detail, bool Failed, DateTimeOffset? At);
