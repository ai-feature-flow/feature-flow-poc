using FeatureFlow.Library;
using FeatureFlow.Model;

namespace FeatureFlow.Interpreter.Tests.Parts;

/// <summary>
/// The core's parts on one run, without <see cref="RunCore"/>: nothing enters a step or follows a route unless a test does,
/// so each class is tested on the state it is given.
/// </summary>
internal sealed class Part
{
    const string Plan = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: plan, level: ticket }
        artifact_types: [std:artifact_types/delivery_plan]
        parameters:
          tier: { type: string, required: true }
        defaults:
          routes:
            by_class: { failure: { escalate: true }, blocked: { escalate: true } }
        steps:
          - id: plan
            agent: { role: std:roles/planner, task: std:tasks/repair_failures, planning: { targets: [self] } }
            outcomes: { planned: success, blocked: blocked }
            produces: [{ name: notes, type: std:artifact_types/delivery_plan }]
          - id: fan
            parallel:
              branches:
                - { id: a, action: test.run, with: { tier_tags: [{ expr: "params.tier" }] } }
                - { id: b, action: test.run }
            routes: { completed: review, any_failed: { escalate: true } }
          - id: review
            action: artifact.validate
            protected: true
          - id: read
            agent: { role: std:roles/planner, task: std:tasks/repair_failures }
            consumes: [{ name: notes }]
            outcomes: { done: success, blocked: blocked }
            routes: { done: { end: completed } }
        """;

    const string Session = """
        api_version: feature-flow/v1
        kind: template
        metadata: { name: session, level: project }
        artifact_types: [std:artifact_types/requirements]
        steps:
          - id: define
            decision:
              type: project.requirements_session
              session:
                repository: acme/api
                files: [{ path: requirements.yaml, name: requirements, type: std:artifact_types/requirements }]
            produces: { submitted: [{ name: requirements, type: std:artifact_types/requirements }] }
            outcomes: { submitted: success, abandoned: failure }
            routes: { submitted: { end: completed }, abandoned: { end: rejected } }
        """;

    public static readonly Probe Lib = new("parts", ("plan", Plan), ("session", Session));

    public Part(string template = "plan", RunOptions? options = null)
    {
        var info = Info("unit");
        var d = new DiagnosticBag();
        var plan = RunData.Load(Lib.Libraries, Probe.Ref(template), info, [], d);
        Assert.True(plan is not null && !d.HasErrors, string.Join("\n", d));
        Run = new RunData(info, options ?? new RunOptions(), Lib.Libraries, Probe.Ref(template), null);
        Run.SetPlan(plan);
        Waits = new Waits(Run);
        Position = new RunPosition(Run, Waits);
        Protected = new ProtectedSteps(Run, Position);
        Joins = new Joins(Run, Position);
        Lookup = new ArtifactLookup(Run);
        Patches = new PlanPatches(Run, Position, Protected, Waits);
        Specs = new StepSpecs(Run, Waits, Lookup, Patches, new Evaluator(Run, () => "work"));
        Records = new RunRecords(Run, Waits, Lookup, Specs);
        Overrides = new RunOverrides(Run, Waits, Position, Protected, Patches);
        Sessions = new Sessions(Run, Lookup, Specs);
        Answers = new Answers(Run, Waits, Protected, Overrides);
        AgentPlans = new AgentPlans(Run, Position, Patches);
    }

    public RunData Run { get; }
    public Waits Waits { get; }
    public RunPosition Position { get; }
    public ProtectedSteps Protected { get; }
    public Joins Joins { get; }
    public ArtifactLookup Lookup { get; }
    public PlanPatches Patches { get; }
    public StepSpecs Specs { get; }
    public RunRecords Records { get; }
    public RunOverrides Overrides { get; }
    public Sessions Sessions { get; }
    public Answers Answers { get; }
    public AgentPlans AgentPlans { get; }

    public static RunInfo Info(string? tier) =>
        Probe.Run() with { Parameters = tier is null ? new Dictionary<string, Model.Yaml.YNode>() : new Dictionary<string, Model.Yaml.YNode> { ["tier"] = new Model.Yaml.YScalar(tier, false, At) } };

    public static readonly SourceLocation At = new("test", 1, 1);

    public Model.Plans.Step Step(string id) => Run.StepById(id)!;

    /// <summary>The step's first execution runs.</summary>
    public StepRecord Running(string id)
    {
        var record = Run.Record(id);
        record.Executions++;
        record.Current = new Execution { Number = record.Executions };
        Run.State.InFlight.Add(id);
        return record;
    }

    public OpenWait Open(WaitKind kind, string stepId) => Waits.AddWait(new OpenWait(Waits.NewWaitId("wait"), kind, stepId, null, "why"));
}
