using FeatureFlow.Api.Contracts;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Api;

/// <summary>
/// An agent session's transcript, the runtime's own output, read as turns (console A4) by that runtime
/// (<see cref="ProviderFactory.ReadTranscript"/>) and given in the API's shape.
/// </summary>
public static class Transcripts
{
    /// <summary>The transcript readers of a host's runtimes, in the order of its factories.</summary>
    public static IReadOnlyList<Func<string, AgentTurns?>> Readers(IEnumerable<ProviderFactory> factories) =>
        factories.Select(f => f.ReadTranscript).OfType<Func<string, AgentTurns?>>().ToList();

    /// <summary>The transcript's turns, by the first reader that knows it, or null when none does.</summary>
    public static TranscriptTurns? Read(string text, IReadOnlyList<Func<string, AgentTurns?>> readers) =>
        readers.Select(read => read(text)).FirstOrDefault(turns => turns is not null) is { } known ? Map(known) : null;

    public static TranscriptTurns Map(AgentTurns read) => new(
        read.Runtime, read.Model, read.Started, read.DurationMs, read.ToolCalls, read.ModelCalls, read.InputTokens, read.OutputTokens,
        read.Turns.Select(Map).ToList(),
        read.Unread.Select(u => new UnreadEvents(u.Type, u.Count)).ToList());

    static TranscriptTurn Map(AgentTurn turn) => new(Map(turn.Kind), turn.At, turn.Text,
        turn.Tool is { } t ? new TranscriptTool(t.Name, t.Summary, t.Arguments, t.Output) : null, turn.Failed);

    static TranscriptTurnKind Map(AgentTurnKind kind) => kind switch
    {
        AgentTurnKind.Prompt => TranscriptTurnKind.Prompt,
        AgentTurnKind.Message => TranscriptTurnKind.Message,
        AgentTurnKind.Reasoning => TranscriptTurnKind.Reasoning,
        AgentTurnKind.Tool => TranscriptTurnKind.Tool,
        AgentTurnKind.Notice => TranscriptTurnKind.Notice,
        AgentTurnKind.Error => TranscriptTurnKind.Error,
        _ => TranscriptTurnKind.Result,
    };
}
