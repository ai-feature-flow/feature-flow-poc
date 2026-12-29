using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Shared;

/// <summary>
/// An agent session's output read as turns and as activity entries (the console's live activity), by its runtime's
/// <see cref="TranscriptReader"/>. Streaming deltas are merged into the turn they build, or dropped where a final event
/// carries the whole, and never make an entry: a message is an entry once complete. Event types read for nothing are
/// passed over; any other, and any line that is not a JSON object, is counted as unread, never fatal. Turns and entries
/// come from the same code for each event, so the two views cannot drift.
/// </summary>
public static class AgentTranscripts
{
    /// <summary>The longest an entry's text or detail is kept, by what it holds (characters; output keeps its tail, the rest their head).</summary>
    public const int MessageCap = 4_000, ReasoningCap = 1_000, SummaryCap = 300, ArgumentsCap = 2_000, OutputCap = 2_000, NoticeCap = 1_000;

    /// <summary>The turns of a stored transcript, read by a new <paramref name="reader"/>, or null when no line is an event of its runtime.</summary>
    public static AgentTurns? Read(string text, TranscriptReader reader)
    {
        var records = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Select(TranscriptReader.ObjectOf).ToList();
        if (!records.Any(r => TranscriptReader.TypeOf(r) is { } type && reader.Knows(type)))
            return null;
        foreach (var record in records)
            reader.Take(record);
        return reader.Turns();
    }
}

/// <summary>
/// Reads a session's output as it grows (<see cref="Feed"/>): each complete line is read, a partial last line is kept for
/// the next chunk, and the activity entries the lines completed are returned. <see cref="Turns"/> is everything read so far.
/// Each runtime's package derives its own. A <paramref name="live"/> reader is read for its entries only: it keeps no turns,
/// forgets a call or message once its entry is made, and keeps only the tail of a shell's output, so what it holds does not
/// grow with the session.
/// </summary>
public abstract class TranscriptReader(bool live)
{
    readonly StringBuilder partial = new();
    readonly List<Turn> turns = [];
    readonly Dictionary<string, Turn> byId = [];
    readonly Dictionary<string, int> unread = [];
    readonly List<ActivityEntry> entries = [];
    int sequence;
    protected string? Model;
    protected DateTimeOffset? Started, Last;
    protected long? DurationMs, InputTokens, OutputTokens;
    protected int ToolCalls, ModelCalls;

    /// <summary>The provider kind of the runtime whose output this reads (<see cref="AgentTurns.Runtime"/>).</summary>
    protected abstract string Runtime { get; }

    /// <summary>Whether an event of this <paramref name="type"/> shows that a stored text is this runtime's output.</summary>
    protected internal abstract bool Knows(string type);

    /// <summary>Reads the complete lines <paramref name="chunk"/> ends, keeping a partial last line, and returns the entries they completed.</summary>
    public IReadOnlyList<ActivityEntry> Feed(string chunk)
    {
        partial.Append(chunk);
        var text = partial.ToString();
        var end = text.LastIndexOf('\n');
        if (end < 0)
            return [];
        partial.Remove(0, end + 1);
        foreach (var line in text[..end].Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            Take(ObjectOf(line));
        var completed = entries.ToList();
        entries.Clear();
        return completed;
    }

    internal void Take(JsonObject? record)
    {
        if (record is null)
            Unread("(unreadable line)");
        else
            Read(record);
    }

    protected abstract void Read(JsonObject record);

    protected void Unread(string type) => unread[type] = unread.GetValueOrDefault(type) + 1;

    public AgentTurns Turns() => new(Runtime, Model, Started, DurationMs ?? (long?)(Last - Started)?.TotalMilliseconds, ToolCalls, ModelCalls, InputTokens,
        OutputTokens,
        turns.Select(t => t.ToTurn()).ToList(), unread.Select(u => new AgentUnread(u.Key, u.Value)).ToList());

    internal static JsonObject? ObjectOf(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    protected internal static string? TypeOf(JsonObject? record) => Text(record?["type"]);

    protected static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    protected static long? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    protected static bool? Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A tool's arguments as indented JSON text; shown as text, so nothing in them needs escaping beyond JSON's own.</summary>
    protected static string? Pretty(JsonNode? node) => node?.ToJsonString(Indented);

    protected sealed class Turn(AgentTurnKind kind, DateTimeOffset? at, string? text)
    {
        public AgentTurnKind Kind { get; } = kind;
        public DateTimeOffset? At { get; } = at;
        public StringBuilder Text { get; } = new(text);
        public string? Name { get; init; }
        public string? Summary { get; set; }
        public string? Arguments { get; init; }
        public string? Output { get; set; }
        public StringBuilder Shell { get; } = new();
        public bool Failed { get; set; }

        public string? ToolOutput => Output ?? (Shell.Length > 0 ? Shell.ToString() : null);

        public AgentTurn ToTurn() => new(Kind, At, Kind == AgentTurnKind.Tool || Text.Length == 0 ? null : Text.ToString(),
            Kind == AgentTurnKind.Tool ? new AgentTool(Name ?? "tool", Summary, Arguments, ToolOutput) : null, Failed);
    }

    protected Turn Add(AgentTurnKind kind, DateTimeOffset? at, string? text, string? id = null)
    {
        var turn = new Turn(kind, at, text);
        if (!live)
            turns.Add(turn);
        if (id is not null)
            byId[id] = turn;
        return turn;
    }

    protected Turn Add(Turn turn, string id)
    {
        if (!live)
            turns.Add(turn);
        byId[id] = turn;
        return turn;
    }

    protected Turn? Find(string? id) => id is not null && byId.TryGetValue(id, out var turn) ? turn : null;

    /// <summary>A streamed piece of the turn <paramref name="id"/> names: the turn starts where its first piece arrives. No entry: the whole follows.</summary>
    protected void Append(AgentTurnKind kind, string? id, DateTimeOffset? at, string? piece)
    {
        if (id is null)
            return;
        (Find(kind + id) ?? Add(kind, at, null, kind + id)).Text.Append(piece);
    }

    /// <summary>The whole of the turn <paramref name="id"/> names: it replaces the pieces streamed, keeping their place, and is an entry.</summary>
    protected void Complete(AgentTurnKind kind, string? id, DateTimeOffset? at, string? whole)
    {
        if (string.IsNullOrEmpty(whole))
            return;
        if (id is not null && Find(kind + id) is { } streamed)
            streamed.Text.Clear().Append(whole);
        else
            Add(kind, at, whole, id is null ? null : kind + id);
        if (live && id is not null)
            byId.Remove(kind + id);
        Said(kind, at, whole);
    }

    /// <summary>A message, reasoning, notice or error as an entry; nothing for empty text.</summary>
    protected void Said(AgentTurnKind kind, DateTimeOffset? at, string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var (entryKind, cap) = kind switch
        {
            AgentTurnKind.Message => (ActivityKinds.Message, AgentTranscripts.MessageCap),
            AgentTurnKind.Reasoning => (ActivityKinds.Reasoning, AgentTranscripts.ReasoningCap),
            AgentTurnKind.Notice => (ActivityKinds.Notice, AgentTranscripts.NoticeCap),
            AgentTurnKind.Error => (ActivityKinds.Error, AgentTranscripts.NoticeCap),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not an entry"),
        };
        Entry(entryKind, at, null, null, Head(text, cap), null, kind == AgentTurnKind.Error);
    }

    /// <summary>A tool call starting, as a turn and an entry.</summary>
    protected Turn ToolStarted(Turn tool, string id)
    {
        ToolCalls++;
        Add(tool, id);
        Entry(ActivityKinds.ToolStarted, tool.At, id, tool.Name, Head(tool.Summary, AgentTranscripts.SummaryCap),
            Head(tool.Arguments, AgentTranscripts.ArgumentsCap), false);
        return tool;
    }

    /// <summary>A tool call finishing, once its output and failure are set on its turn, as an entry.</summary>
    protected void ToolFinished(Turn tool, string? id, DateTimeOffset? at)
    {
        Entry(ActivityKinds.ToolFinished, at, id, tool.Name, null, Tail(tool.ToolOutput, AgentTranscripts.OutputCap), tool.Failed);
        if (live && id is not null)
            byId.Remove(id);
    }

    /// <summary>A piece of a running shell's output; a live reader keeps only as much of its tail as an entry shows.</summary>
    protected void ShellOutput(Turn? tool, string? piece)
    {
        if (tool is null)
            return;
        tool.Shell.Append(piece);
        if (live && tool.Shell.Length > AgentTranscripts.OutputCap + 1)
            tool.Shell.Remove(0, tool.Shell.Length - AgentTranscripts.OutputCap - 1);
    }

    void Entry(string kind, DateTimeOffset? at, string? callId, string? name, string? text, string? detail, bool failed) =>
        entries.Add(new ActivityEntry(++sequence, kind, callId, name, text, detail, failed, at));

    static string? Head(string? text, int cap) => text is { } t && t.Length > cap ? t[..cap] + "…" : text;

    static string? Tail(string? text, int cap) => text is { } t && t.Length > cap ? "…" + t[^cap..] : text;

    protected DateTimeOffset? At(JsonObject record)
    {
        var at = DateTimeOffset.TryParse(Text(record["timestamp"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t : (DateTimeOffset?)null;
        Started ??= at;
        Last = at ?? Last;
        return at;
    }
}
