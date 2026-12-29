using FeatureFlow.Interpreter;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Library;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Testing.Workflows;

/// <summary>The result of one workflow test: whether it passed, why not, and what the run did.</summary>
public sealed record WorkflowTestResult(
    string Name,
    string File,
    IReadOnlyList<string> Failures,
    string Status,
    IReadOnlyList<string> Path,
    IReadOnlyList<TraceEntry> Trace)
{
    public bool Passed => Failures.Count == 0;
}

/// <summary>
/// Re-drives a template from a workflow test file: the interpreter's core runs the plan with no Temporal and no
/// providers, and each step's outcome comes from the script. Steps finish one at a time, in the order they started, so
/// a run is deterministic. A step the script does not list takes its first success outcome; an output it does not list
/// takes its type's zero value.
/// </summary>
public static class WorkflowTestRunner
{
    /// <summary>Inputs given before the runner gives up on a run that does not settle, such as an unbounded loop.</summary>
    public const int MaxInputs = 5000;

    /// <summary>Runs every <c>*.yaml</c> test in a folder, or one file, against the library holding it and any others.</summary>
    public static IReadOnlyList<WorkflowTestResult> RunPath(string path, IEnumerable<string>? otherLibraries = null, RunOptions? options = null)
    {
        var files = Directory.Exists(path)
            ? Directory.GetFiles(path, "*.yaml").Order(StringComparer.Ordinal).ToList()
            : [path];
        var results = new List<WorkflowTestResult>();
        foreach (var file in files)
        {
            var diagnostics = new DiagnosticBag();
            var libraries = OpenLibraries(file, otherLibraries ?? [], diagnostics);
            var test = WorkflowTestReader.Read(file, diagnostics);
            if (test is null || libraries is null || diagnostics.HasErrors)
            {
                results.Add(new WorkflowTestResult(test?.Name ?? System.IO.Path.GetFileNameWithoutExtension(file), file,
                    diagnostics.Where(x => x.Blocks).Select(x => x.ToString()).DefaultIfEmpty("the test file could not be read").ToList(), "", [], []));
                continue;
            }

            results.Add(Run(test, libraries, options));
        }

        return results;
    }

    /// <summary>The library a test file belongs to (the folder above <c>tests/</c>), and any others named.</summary>
    static LibrarySet? OpenLibraries(string file, IEnumerable<string> others, DiagnosticBag d)
    {
        var list = new List<Library.Library>();
        var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!;
        var owner = System.IO.Path.GetDirectoryName(folder);
        if (owner is not null && System.IO.File.Exists(System.IO.Path.Combine(owner, "library.yaml")) && Library.Library.Open(owner, d) is { } own)
            list.Add(own);
        foreach (var root in others)
            if (Library.Library.Open(root, d) is { } other)
                list.Add(other);
        return list.Count == 0 ? null : new LibrarySet(list);
    }

    public static WorkflowTestResult Run(WorkflowTest test, LibrarySet libraries, RunOptions? options = null)
    {
        var failures = new List<string>();
        var observedChecks = new SortedSet<int>();
        var findings = new ScriptedFindings(test.Findings);
        var run = new RunInfo($"test-{test.Name}", test.Repositories, test.Parameters);
        var (core, diagnostics) = RunCore.Start(libraries, test.Template, run, options, findings);
        foreach (var d in diagnostics.Where(d => d.Blocks))
            observedChecks.Add(d.Check);

        if (core is null)
        {
            CompareChecks(test, observedChecks, failures, diagnostics);
            if (test.ExpectValidationErrors.Count == 0)
                failures.Add("the template did not load: " + string.Join("; ", diagnostics.Where(d => d.Blocks).Take(5)));
            return new WorkflowTestResult(test.Name, test.File, failures, "", [], []);
        }

        var patchDiagnostics = new List<Diagnostic>();
        var patchPending = test.Patch is not null;
        if (test.Patch is { ProposedBy.StepId: null })
        {
            // The test file stands in for the API, which names the authenticated proposer.
            Record(core.Apply(new PatchProposed(test.Patch, test.Patch.ProposedBy)), observedChecks, patchDiagnostics, failures);
            patchPending = false;
        }

        // A person's overrides, made as an administrator would: protected content and beyond the hard ceiling included.
        foreach (var o in test.Overrides)
        {
            RunInput input = o.Key switch
            {
                "breakpoint" => new BreakpointSet(o.StepId, true, "test"),
                "skip" => new StepSkipped(o.StepId, o.Outcome!, "test", "the test file", MayTouchProtected: true),
                _ => new AttemptsGranted(o.StepId, o.Attempts, BeyondHardCeiling: true, "test", "the test file"),
            };
            // The test names the step to skip, so it confirms the protected steps inside it.
            if (input is StepSkipped skip && core.SteeringCheck(skip) is { Confirm: { } impact })
                input = skip with { Confirmed = impact };
            var applied = core.Apply(input);
            if (!applied.Accepted)
                failures.Add($"the override {o.Key} {o.StepId} was refused: {string.Join("; ", applied.Errors)}");
        }

        var answered = new Dictionary<string, int>(StringComparer.Ordinal);
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var queue = new List<(string StepId, int Execution, string? Gate)>();
        var cleanUps = new List<string>();
        var tries = new Dictionary<(string, int), int>();
        var contexts = new Dictionary<(string, int), string?>();
        var consumed = new Dictionary<(string, int), List<string>>();
        var inputs = 0;
        while (true)
        {
            foreach (var command in core.Advance())
            {
                switch (command)
                {
                    case StartStep s:
                        // The run context as the core renders it into the agent's spec when this execution starts.
                        if (test.ExpectContext.ContainsKey(s.StepId))
                            contexts[(s.StepId, s.Execution)] = core.StepSpec(s.StepId).Spec?.Agent?.RunContext;
                        if (test.ExpectConsumed.ContainsKey(s.StepId))
                            consumed[(s.StepId, s.Execution)] = Resolved(core, s.StepId);
                        queue.Add((s.StepId, s.Execution, null));
                        break;
                    case StartChild s:
                        if (test.ExpectConsumed.ContainsKey(s.StepId))
                            consumed[(s.StepId, s.Execution)] = Resolved(core, s.StepId);
                        // A child run is not started here: the script gives its run.child step's outcome as for any step.
                        queue.Add((s.StepId, s.Execution, null));
                        break;
                    case OpenGate o:
                        if (test.ExpectConsumed.ContainsKey(o.StepId))
                            consumed[(o.StepId, o.Execution)] = Resolved(core, o.StepId);
                        queue.Add((o.StepId, o.Execution, o.WaitId));
                        break;
                    case CancelStep c:
                        queue.RemoveAll(q => q.StepId == c.StepId);
                        break;
                    case CleanUp c:
                        cleanUps.Add(c.StepId);
                        break;
                }
            }

            if (queue.Count == 0 && core.State.Status == RunStatus.Running && NextAnswer(test, core, answered) is { } answer)
            {
                // Settled at a breakpoint or intervention the file answers: a person answers it, through the shell's routing, and the run goes on.
                var given = core.Answer(answer);
                if (!given.Accepted)
                {
                    failures.Add("the answer was refused: " + string.Join("; ", given.Errors));
                    break;
                }

                continue;
            }

            if (queue.Count == 0 || core.State.Status != RunStatus.Running)
                break;
            if (++inputs > MaxInputs)
            {
                failures.Add($"the run did not settle within {MaxInputs} step results: an unbounded loop?");
                break;
            }

            var (stepId, execution, gate) = queue[0];
            queue.RemoveAt(0);
            var step = core.StepById(stepId)!;
            var visits = test.Script.GetValueOrDefault(stepId);
            var visit = visits is null ? new Visit(null) : visits[Math.Min(execution - 1, visits.Count - 1)];
            var outcome = visit.Outcome ?? FirstSuccess(step);
            if (outcome is null)
            {
                failures.Add($"{stepId} has no success outcome to take by default; script it");
                break;
            }

            RunInput input;
            if (gate is not null)
            {
                // A person answers the gate as the shell routes it. A session's submission produces the artifacts its outcome
                // promises; any other answer none.
                var submitted = Promised(step, outcome).ToDictionary(n => n, n => $"artifact:{stepId}/{n}/{execution}");
                var gateAnswer = core.Answer(new AnswerArgs(gate, "test", outcome, Artifacts: submitted.Count == 0 ? null : submitted, Reason: visit.Reason));
                if (!gateAnswer.Accepted)
                {
                    failures.Add("the script was refused: " + string.Join("; ", gateAnswer.Errors));
                    break;
                }

                continue;
            }

            // The agent asks this visit's questions while its step runs; each is answered, times out, or is left to the step's end.
            foreach (var q in test.Questions.GetValueOrDefault(stepId)?.Where(q => q.Visit == execution && asked.Add(q.Id)) ?? [])
                if (Ask(core, stepId, execution, q) is { } refused)
                    failures.Add(refused);

            if (visit.Error == "infrastructure" && tries.GetValueOrDefault((stepId, execution)) < visit.Times)
            {
                tries[(stepId, execution)] = tries.GetValueOrDefault((stepId, execution)) + 1;
                input = new StepFailed(stepId, ErrorClass.Infrastructure, "scripted infrastructure failure");
            }
            else if (visit.Error == "work")
                input = new StepFailed(stepId, ErrorClass.Work, "scripted work failure");
            else
            {
                PatchDocument? patch = null;
                if (patchPending && test.Patch!.ProposedBy.StepId == stepId)
                {
                    patch = test.Patch;
                    patchPending = false;
                }
                else if (step.Descriptor?.Handling == ActionHandling.Expand)
                {
                    var (spec, refusal) = core.StepSpec(stepId);
                    var lists = test.Expand.GetValueOrDefault(stepId);
                    var items = lists is null ? [] : lists[Math.Min(execution - 1, lists.Count - 1)];
                    var (built, error) = spec is null ? (null, refusal) : PlanExpansion.Build(core, stepId, spec.Inputs, items);
                    if (error is not null)
                    {
                        failures.Add(error);
                        break;
                    }

                    patch = built;
                }

                var outputs = Outputs(step, test.Outputs.GetValueOrDefault(stepId), execution, failures);
                var artifacts = Promised(step, outcome).ToDictionary(n => n, n => $"artifact:{stepId}/{n}/{execution}");
                input = new StepCompleted(stepId, outcome, outputs, artifacts, patch);
            }

            var result = core.Apply(input);
            if (!result.Accepted && result.Patch is { Status: PatchStatus.Rejected } && input is StepCompleted withPatch)
            {
                // An agent's invalid patch is a contract error; in a correction turn the agent withdraws it.
                Record(new ApplyResult(true, [], result.Patch), observedChecks, patchDiagnostics, failures);
                result = core.Apply(withPatch with { Patch = null });
            }

            if (!result.Accepted)
            {
                failures.Add("the script was refused: " + string.Join("; ", result.Errors));
                break;
            }

            if (result.Patch is not null)
                Record(result, observedChecks, patchDiagnostics, failures);
        }

        // Names are checked against every revision, since a patch may add steps.
        foreach (var id in test.Script.Keys.Concat(test.Outputs.Keys).Concat(test.Expand.Keys).Concat(test.ExpectExecutions.Keys)
                     .Concat(test.Answers.Keys).Concat(test.Questions.Keys).Concat(test.ExpectContext.Keys).Concat(test.ExpectConsumed.Keys)
                     .Concat(test.ExpectBranches.Keys).Concat(test.Overrides.Select(o => o.StepId)).Distinct())
            if (!core.State.IdHistory.Contains(id))
                failures.Add($"'{id}' is not a step of {test.Template} in any revision of the run");

        var path = core.State.Trace.Where(t => t.Kind == "started").Select(t => t.StepId).ToList();
        var status = core.State.Status.Name();
        foreach (var t in core.State.Trace.Where(t => t.Kind == "evaluation_failed" && test.ExpectEscalated?.Contains(t.StepId) != true))
            failures.Add($"{t.StepId}: {t.Detail}");
        if (test.ExpectCleanUp is { } expectCleanUp && !expectCleanUp.SequenceEqual(cleanUps))
            failures.Add($"clean_up commands were [{string.Join(", ", cleanUps)}], expected [{string.Join(", ", expectCleanUp)}]");
        var skipped = core.State.Trace.Where(t => t.Kind == "skipped").Select(t => t.StepId).ToList();
        if (test.ExpectSkipped is { } expectSkipped && !expectSkipped.SequenceEqual(skipped))
            failures.Add($"skipped steps were [{string.Join(", ", skipped)}], expected [{string.Join(", ", expectSkipped)}]");
        foreach (var (id, list) in test.Answers.Where(a => answered.GetValueOrDefault(a.Key) < a.Value.Count))
            failures.Add($"{id}: {list.Count - answered.GetValueOrDefault(id)} answer(s) were not used: no breakpoint, intervention or patch approval opened " +
                "there for them");
        foreach (var q in test.Questions.Values.SelectMany(l => l).Where(q => !asked.Contains(q.Id)))
            failures.Add($"question {q.Id} was not asked: its step had no visit {q.Visit}");
        foreach (var (id, how) in test.ExpectQuestions)
            if (core.State.Closed.LastOrDefault(c => c.Id == id)?.How is var closed && closed != how)
                failures.Add($"question {id} {(closed is null ? "did not close" : "closed " + closed)}, expected {how}");
        foreach (var (id, byExecution) in test.ExpectContext)
            foreach (var (execution, texts) in byExecution)
                if (!contexts.TryGetValue((id, execution), out var context))
                    failures.Add($"{id} execution {execution} did not start as an agent step, so its run context was not seen");
                else
                    foreach (var text in texts.Where(t => context?.Contains(t, StringComparison.Ordinal) != true))
                        failures.Add($"{id} execution {execution}: its run context does not contain '{text}': {context ?? "(none)"}");
        foreach (var (id, byExecution) in test.ExpectConsumed)
            foreach (var (execution, keys) in byExecution)
                if (!consumed.TryGetValue((id, execution), out var had))
                    failures.Add($"{id} execution {execution} did not start, so what it consumed was not seen");
                else
                    foreach (var key in keys.Where(k => !had.Contains(k)))
                        failures.Add($"{id} execution {execution} did not consume '{key}'; it consumed [{string.Join(", ", had)}]");
        foreach (var (id, expectBranches) in test.ExpectBranches)
            if (core.StepById(id)?.Container is not { } container)
                failures.Add($"{id} is not a parallel or chain in the final plan, so it has no branches");
            else if (container.Branches.Select(b => b.Steps.FirstOrDefault()?.Id ?? "").ToList() is var branches && !expectBranches.SequenceEqual(branches))
                failures.Add($"{id}'s branches are [{string.Join(", ", branches)}], expected [{string.Join(", ", expectBranches)}]");

        CompareChecks(test, observedChecks, failures, patchDiagnostics);
        if (test.ExpectStatus is { } expected && expected != status)
            failures.Add($"status is {status}, expected {expected}; the run ended: {core.State.Trace.LastOrDefault()}");
        if (test.ExpectPath is { } exact && !exact.SequenceEqual(path))
            failures.Add($"path is [{string.Join(", ", path)}], expected [{string.Join(", ", exact)}]");
        if (test.ExpectPathIncludes is { } includes && Missing(includes, path) is { } missing)
            failures.Add($"path [{string.Join(", ", path)}] does not include, in order, [{string.Join(", ", includes)}]: '{missing}' not found after the " +
                "entries before it");
        foreach (var (id, count) in test.ExpectExecutions)
            if (path.Count(p => p == id) is var actual && actual != count)
                failures.Add($"{id} ran {actual} time(s), expected {count}");
        var escalated = core.State.Waits.Where(w => w.Kind == WaitKind.Intervention).Select(w => w.StepId).Distinct().Order(StringComparer.Ordinal).ToList();
        if (test.ExpectEscalated is { } expectEscalated && !expectEscalated.Order(StringComparer.Ordinal).SequenceEqual(escalated))
            failures.Add($"open escalations are [{string.Join(", ", escalated)}], expected [{string.Join(", ", expectEscalated)}]");
        if (test.ExpectEscalated is null && escalated.Count > 0 && test.ExpectStatus is not "running")
            failures.Add($"unexpected open escalations: {string.Join("; ", core.State.Waits.Select(w => $"{w.StepId}: {w.Reason}"))}");

        return new WorkflowTestResult(test.Name, test.File, failures, status, path, core.State.Trace.ToList());
    }

    /// <summary>The keys of the artifacts a step consumes that resolve now, as its execution starts: what is staged for it.</summary>
    static List<string> Resolved(RunCore core, string stepId) =>
        core.Consumed(stepId).Where(c => c.LedgerView || c.Reference is not null).Select(c => c.Key).Distinct().ToList();

    static void Record(ApplyResult result, SortedSet<int> observed, List<Diagnostic> diagnostics, List<string> failures)
    {
        if (!result.Accepted)
        {
            failures.Add("the patch was refused: " + string.Join("; ", result.Errors));
            return;
        }

        foreach (var d in result.Patch!.Diagnostics.Where(d => d.Blocks))
        {
            observed.Add(d.Check);
            diagnostics.Add(d);
        }
    }

    static void CompareChecks(WorkflowTest test, SortedSet<int> observed, List<string> failures, IEnumerable<Diagnostic> diagnostics)
    {
        var expected = test.ExpectValidationErrors.Distinct().Order().ToList();
        if (!expected.SequenceEqual(observed))
            failures.Add($"blocking checks are [{string.Join(", ", observed)}], expected [{string.Join(", ", expected)}]"
                         + (observed.Count > 0 ? ": " + string.Join("; ", diagnostics.Where(d => d.Blocks).Take(5)) : ""));
    }

    static string? Missing(IReadOnlyList<string> includes, IReadOnlyList<string> path)
    {
        var at = 0;
        foreach (var item in includes)
        {
            while (at < path.Count && path[at] != item)
                at++;
            if (at == path.Count)
                return item;
            at++;
        }

        return null;
    }

    /// <summary>
    /// The file's next answer to a breakpoint, intervention or patch approval open now, in the order they opened, as a
    /// person gives it; null when it gives none.
    /// </summary>
    static Interpreter.Wire.AnswerArgs? NextAnswer(WorkflowTest test, RunCore core, Dictionary<string, int> answered)
    {
        foreach (var wait in core.State.Waits.Where(w => w.Kind is WaitKind.Breakpoint or WaitKind.Intervention or WaitKind.PatchApproval))
        {
            var used = answered.GetValueOrDefault(wait.StepId);
            if (test.Answers.GetValueOrDefault(wait.StepId) is not { } list || used >= list.Count)
                continue;
            answered[wait.StepId] = used + 1;
            var a = list[used];
            return new Interpreter.Wire.AnswerArgs(wait.Id, "test", Action: a.Action, StepId: a.StepId, CleanUp: a.CleanUp, Attempts: a.Attempts,
                Status: a.Status, BeyondHardCeiling: true);
        }

        return null;
    }

    /// <summary>When a scripted question is asked; its deadline is this plus <see cref="QuestionTimeout"/>.</summary>
    static readonly DateTimeOffset Asked = DateTimeOffset.UnixEpoch;

    static readonly TimeSpan QuestionTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// An agent's question, held by the core as the agent worker's report of it is, then a person's answer through the core's
    /// routing (<c>RunCore.Answer</c>, as the shell's <c>answer</c> update) or its deadline passing.
    /// </summary>
    static string? Ask(RunCore core, string stepId, int execution, TestQuestion q)
    {
        var opened = core.Apply(new QuestionOpened(q.Id, stepId, core.StepKey(stepId, execution), q.Ask, q.Options, QuestionTimeout, Asked));
        if (!opened.Accepted)
            return $"question {q.Id} was not held: {string.Join("; ", opened.Errors)}";
        var closed = q.Answer is not null ? core.Answer(new Interpreter.Wire.AnswerArgs(q.Id, "test", q.Answer))
            : q.TimesOut ? core.Apply(new WaitTimerFired(q.Id, Asked + QuestionTimeout))
            : ApplyResult.Ok;
        return closed.Accepted ? null : $"the answer to question {q.Id} was refused: {string.Join("; ", closed.Errors)}";
    }

    static string? FirstSuccess(Step step) =>
        step.Outcomes().FirstOrDefault(o => o.Class == OutcomeClass.Success)?.Name;

    /// <summary>The visit's scripted outputs, and every other output the step publishes at its type's zero value.</summary>
    static Dictionary<string, object?> Outputs(Step step, List<YMap>? scripted, int execution, List<string> failures)
    {
        var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        var names = step.Outputs.Select(o => o.Name).ToList();
        if (step.Form == StepForm.Agent)
            names.AddRange(Actions.AgentEngineOutputs.Select(o => o.Name));
        else if (step.Descriptor?.Outputs is { } fixedOutputs)
            names.AddRange(fixedOutputs.Select(o => o.Name));
        foreach (var name in names.Distinct())
            outputs[name] = Zero(RunCore.OutputType(step, name), name);

        // `~` means the step does not report the output.
        if (scripted is { Count: > 0 })
            foreach (var (key, value) in scripted[Math.Min(execution - 1, scripted.Count - 1)].Entries)
                if (value is YScalar { IsNull: true })
                    outputs.Remove(key.Text);
                else
                    outputs[key.Text] = value.ToPlain();
        return outputs;
    }

    static object? Zero(string? type, string name) => name == "coverage_known" ? true : type switch
    {
        "number" => 0L,
        "boolean" => false,
        "string" => "",
        "array" => new List<object?>(),
        _ => null,
    };

    /// <summary>
    /// The <c>findings</c> namespace from the test file: entry k is the value at the k-th route evaluation that
    /// reads the name; the last entry repeats; an unlisted name reads 0.
    /// </summary>
    sealed class ScriptedFindings(Dictionary<string, List<long>> values) : IFindingsSource
    {
        readonly Dictionary<string, int> reads = new(StringComparer.Ordinal);

        public long Read(string name)
        {
            if (!values.TryGetValue(name, out var list) || list.Count == 0)
                return 0;
            var k = reads.GetValueOrDefault(name);
            reads[name] = k + 1;
            return list[Math.Min(k, list.Count - 1)];
        }
    }

    static IReadOnlyList<string> Promised(Step step, string outcome) => RunCore.Promised(step, outcome);
}
