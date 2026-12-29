using System.Text.Json.Nodes;
using FeatureFlow.Providers.Abstractions;
using FeatureFlow.Providers.Shared;

namespace Acme.Providers;

/// <summary>
/// Acme's agent runtime (docs/06 section 3.2), kind <c>acme_agent</c>: an imagined CLI, <c>acme-agent</c>, that prints JSON
/// lines. It shows what a runtime supplies to run in a sandbox; the session's lifecycle is <see cref="SandboxedAgentRuntime"/>'s.
/// The sample builds it and lists its factory; no CLI of this name exists, so nothing runs it.
/// </summary>
public sealed class AcmeRuntime(AgentRuntimeOptions options, Func<ISandboxProvider> sandboxes, Func<IArtifactStoreProvider> store)
    : SandboxedAgentRuntime(options, sandboxes, store)
{
    public const string KindName = "acme_agent";

    protected override string Kind => KindName;

    public override IReadOnlyDictionary<string, IReadOnlyList<string>> ToolClasses { get; } = new Dictionary<string, IReadOnlyList<string>>
    {
        [ToolClass.Read] = ["open"],
        [ToolClass.Search] = ["find"],
        [ToolClass.Edit] = ["save"],
        [ToolClass.Shell] = ["run"],
    };

    protected override IReadOnlyList<string> PathFields { get; } = ["path"];

    protected override string EngineToolPrefix => "engine/";

    protected override HookReply Unreachable { get; } = new(2);

    public override HookReply Deny(string reason) => new(2, Error: reason);

    protected override TranscriptReader LiveReader() => new AcmeReader(live: true);

    public override string CommandLine(AgentTask task, string promptFile, bool resume) =>
        $"exec {Quote(Options.Executable)} --model {Quote(task.Model ?? Options.Model)} --session {StableSessionId(task.Step.IdempotencyKey)}"
        + $"{(resume ? " --resume" : "")} --tools {Quote(string.Join(",", Tools(task)))} --settings {AgentFolder}/acme.json < {Quote(promptFile)}";

    protected override IReadOnlyDictionary<string, string> RuntimeEnvironment(AgentTask task, AgentLimits limits, EngineEndpoints engine, AgentPaths paths) =>
        new Dictionary<string, string> { ["ACME_API_URL"] = engine.ModelBaseUrl, ["ACME_API_KEY"] = engine.StepToken };

    protected override IEnumerable<(string Path, string Content)> Files(AgentTask task, AgentLimits limits)
    {
        var settings = new JsonObject
        {
            ["before_tool"] = HookCommand("pre_tool_use"),
            ["after_tool"] = HookCommand("post_tool_use"),
            ["hook_timeout_seconds"] = (int)HookTimeout.TotalSeconds,
            ["mcp"] = new JsonObject { ["command"] = "/ff/bin/ff-sandbox mcp", ["env"] = ClientEnvironment(task, limits) },
        };
        return [($"{AgentFolder}/acme.json", settings.ToJsonString())];
    }

    protected override Transcript Read(string output) =>
        new(AgentTranscripts.Read(output, new AcmeReader())?.Turns.LastOrDefault(t => t.Kind == AgentTurnKind.Message)?.Text, null);
}

/// <summary>Reads <c>acme-agent</c>'s output: <c>acme_said</c>, <c>acme_tool</c> and <c>acme_tool_done</c> events.</summary>
public sealed class AcmeReader(bool live = false) : TranscriptReader(live)
{
    protected override string Runtime => AcmeRuntime.KindName;

    protected override bool Knows(string type) => type.StartsWith("acme_", StringComparison.Ordinal);

    protected override void Read(JsonObject record)
    {
        var at = At(record);
        var id = Text(record["id"]);
        switch (TypeOf(record))
        {
            case "acme_said":
                Complete(AgentTurnKind.Message, id, at, Text(record["text"]));
                break;
            case "acme_tool" when id is not null:
                ToolStarted(new Turn(AgentTurnKind.Tool, at, null) { Name = Text(record["name"]), Arguments = Pretty(record["input"]) }, id);
                break;
            case "acme_tool_done" when Find(id) is { } tool:
                tool.Output = Text(record["output"]);
                tool.Failed = Flag(record["ok"]) == false;
                ToolFinished(tool, id, at);
                break;
            case var other:
                Unread(other ?? "(no type)");
                break;
        }
    }
}
