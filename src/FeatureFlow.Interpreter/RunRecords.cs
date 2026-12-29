using System.Globalization;
using System.Text;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>
/// What the shell writes to the record store and shows of the run: the timeline, the artifacts produced, the plan revisions, the step
/// counters and the waits, each drained as it is taken, and a wait's description.
/// </summary>
internal sealed class RunRecords(RunData run, Waits waits, ArtifactLookup lookup, StepSpecs specs)
{
    /// <summary>The timeline entries not yet recorded, drained for the record store.</summary>
    public IReadOnlyList<TraceEntry> TakeTimeline()
    {
        var entries = run.State.Trace.ToList();
        run.State.Trace.Clear();
        return entries;
    }

    /// <summary>The artifacts steps and answers produced since the last record, drained for the artifact index.</summary>
    public IReadOnlyList<ProducedArtifact> TakeProduced()
    {
        var produced = run.State.Produced.ToList();
        run.State.Produced.Clear();
        return produced;
    }

    /// <summary>
    /// The steps whose counters changed since the last take, by step id, for the record store's step states (A2): executions,
    /// attempts used, allowed with grants (null for a step that uses none) and granted. What was taken is this core's alone,
    /// not carried, so a core resumed after a hand-over gives every step again.
    /// </summary>
    public IReadOnlyList<StepCounters> TakeStepCounters()
    {
        var changed = new List<StepCounters>();
        foreach (var (id, record) in run.State.Steps.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var step = run.StepById(id);
            var counters = new StepCounters(id, record.Executions, record.AttemptsUsed,
                step is { ConsumesAttempts: true } ? run.Allowance(step) + record.AttemptsGranted : null, record.AttemptsGranted);
            if (countersTaken.GetValueOrDefault(id) == counters)
                continue;
            countersTaken[id] = counters;
            changed.Add(counters);
        }

        return changed;
    }

    readonly Dictionary<string, StepCounters> countersTaken = new(StringComparer.Ordinal);

    /// <summary>How many plan revisions have been taken, carried over a hand-over (<see cref="CarriedCore.RevisionsTaken"/>).</summary>
    public int RevisionsTaken { get; set; }

    /// <summary>
    /// The plan revisions accepted since the last take, revision 1 first, drained for the artifact index (LOG 404). The
    /// count taken is carried (<see cref="CarriedCore.RevisionsTaken"/>), so a hand-over takes only revisions not yet taken:
    /// each revision holds every patch before it, and taking them all again would grow the history with each hand-over (LOG 430).
    /// </summary>
    public IReadOnlyList<PlanSource> TakeRevisions()
    {
        if (run.Template is not { } template)
            return [];
        var info = CarriedRunInfo.From(run.Info);
        var patches = run.State.Patches.Select(PatchReader.Write).ToList();
        var revisions = Enumerable.Range(RevisionsTaken + 1, run.State.Revision - RevisionsTaken)
            .Select(n => new PlanSource(run.Info.Id, template.ToString(), n, info.Repositories, info.Parameters, patches.Take(n - 1).ToList()))
            .ToList();
        RevisionsTaken = run.State.Revision;
        return revisions;
    }

    /// <summary>
    /// The waits opened and closed since the shell last recorded, drained: each to record, opened with its description or
    /// closed, leaving out one that opened and closed in between, since no one saw it; and each question that closed answered or
    /// timed out, whose record the agent endpoint long-polls for its answer (docs/04 section 3.4).
    /// </summary>
    public (IReadOnlyList<WaitShown> Waits, IReadOnlyList<QuestionClosed> Questions) TakeWaitChanges()
    {
        var changes = run.State.WaitChanges.ToList();
        run.State.WaitChanges.Clear();
        var waits = new List<WaitShown>();
        var questions = new List<QuestionClosed>();
        foreach (var (wait, opened) in changes)
        {
            if (!changes.Any(c => c.Wait.Id == wait.Id && c.Open != opened))
                waits.Add(new WaitShown(wait.Id, wait.StepId, opened ? Describe(wait) : null));
            if (!opened && wait.Kind == WaitKind.Question && run.State.Closed.LastOrDefault(c => c.Id == wait.Id) is { How: WaitEnds.Answered or WaitEnds.TimedOut } closed)
                questions.Add(new QuestionClosed(wait.Id, wait.StepKey!, wait.Reason, wait.Options ?? [], closed.How == WaitEnds.Answered, closed.Key));
        }

        return (waits, questions);
    }

    /// <summary>The open waits, for the workflow's query.</summary>
    public IReadOnlyList<WaitView> WaitViews() => run.State.Waits.Select(w => new WaitView(w.Id, w.Kind.ToString(), w.StepId, w.Reason)).ToList();

    /// <summary>
    /// A wait as the record store shows it: its kind, its decision type at the run's level, the choices that answer it, and
    /// the text to show (a gate's rendered prompt, a question's text, else the core's reason), so Slack, the console and the
    /// CLI show the same. A gate also names what its step consumes as it opens, the revisions the person ratifies (LOG 394).
    /// The choices that need a person's reason (LOG 502) are those that route the step as a failure or end the run: a gate's
    /// outcomes of class failure, an action decision's reject and merge_anyway, and <c>end</c> at an intervention or a breakpoint; the API
    /// refuses them without one. An intervention also says why it stopped its step (<see cref="CauseOf"/>), and a patch
    /// approval of a plan patch holds the patch (<see cref="PatchOf"/>).
    /// </summary>
    public WaitDescription Describe(OpenWait wait)
    {
        var level = run.Plan.Document.Level ?? "run";
        var step = run.StepById(wait.StepId);
        var kind = wait.Kind.Name();
        var consumed = wait.Kind == WaitKind.Gate && step is not null ? lookup.Consumed(step.Id).Where(c => !c.LedgerView).ToList() : null;
        return wait.Kind switch
        {
            WaitKind.Gate when step?.Form == StepForm.Action => new(kind, waits.ActionDecisionTypeOf(step.Id) ?? $"{level}.decision", Waits.ActionChoices(wait), wait.Reason, consumed,
                Waits.ActionChoices(wait).Where(c => c is ActionDecisions.Reject or ActionDecisions.MergeAnyway).ToList()),
            WaitKind.Gate => new(kind, step?.Decision?.Type ?? $"{level}.decision", step?.DeclaredOutcomes.Select(o => o.Name).ToList() ?? [], GatePrompt(wait, step), consumed,
                step?.DeclaredOutcomes.Where(o => o.Class == OutcomeClass.Failure).Select(o => o.Name).ToList() ?? []),
            WaitKind.Question => new(kind, $"{level}.question", wait.Options ?? [], wait.Reason),
            WaitKind.PatchApproval => new(kind, $"{level}.patch_approval", Answers.PatchChoices, PatchPrompt(wait), Patch: PatchOf(wait)),
            WaitKind.Breakpoint => new(kind, $"{level}.breakpoint", Recoveries.For(wait.Kind), wait.Reason, ReasonRequired: [Recoveries.Name(RecoveryKind.End)]),
            _ => new(kind, $"{level}.escalation", Recoveries.For(wait.Kind), wait.Reason, ReasonRequired: [Recoveries.Name(RecoveryKind.End)], Cause: CauseOf(wait)),
        };
    }

    /// <summary>
    /// Why an intervention stopped its step (A11): the core's reason and the outcome, the step's own last report summary, its
    /// attempts used and allowed with grants (null for a step that uses none), and every retry cause addressed to it, oldest
    /// first, while the run context keeps them (LOG 513). A cause another step's failure made names that step and its outcome;
    /// a failed attempt's names neither.
    /// </summary>
    WaitCauseInfo CauseOf(OpenWait wait)
    {
        var record = run.State.Steps.GetValueOrDefault(wait.StepId);
        var step = run.StepById(wait.StepId) is { ConsumesAttempts: true } s && record is not null ? s : null;
        var said = run.State.Context.LastOrDefault(c => c.Kind == ContextKinds.Summary && c.StepId == wait.StepId)?.Text;
        var sentBack = run.State.Context.Where(c => c.Kind == ContextKinds.RetryCause && c.StepId == wait.StepId)
            .Select(c => new SentBackInfo(c.Execution, c.ByStep, c.Outcome, c.Text)).ToList();
        return new WaitCauseInfo(wait.StepId, wait.Outcome, wait.Reason, said, step is null ? null : record!.AttemptsUsed,
            step is null ? null : run.Allowance(step) + record!.AttemptsGranted, sentBack);
    }

    /// <summary>
    /// The plan patch a patch approval waits on (A8): who proposed it, its reason, why it needs a person, where the run
    /// continues, its base revision, whether a child proposed it, and the patch as written. Null for a library override's
    /// approval, which holds no patch.
    /// </summary>
    static WaitPatchInfo? PatchOf(OpenWait wait) => wait.Patch is not { } patch
        ? null
        : new WaitPatchInfo(patch.ProposedBy.Type, patch.ProposedBy.StepId, patch.Reason, wait.NeedsApproval ?? [wait.Reason],
            patch.ResumeAt, patch.BaseRevision, wait.FromChild, PatchReader.Write(patch));

    /// <summary>A decision's rendered prompt, else the core's reason.</summary>
    string GatePrompt(OpenWait wait, Step? step)
    {
        if (step?.Decision?.Prompt is not { Unbound: false } prompt)
            return wait.Reason;
        try
        {
            return specs.RenderPrompt(step.Id, prompt.Text) is { Length: > 0 } text ? text : wait.Reason;
        }
        catch (EvaluationException)
        {
            return wait.Reason;
        }
    }

    /// <summary>The most a patch approval's prompt holds, in UTF-8 bytes: the changes are cut to fit.</summary>
    public const int MaxPatchPrompt = 8 * 1024;

    /// <summary>
    /// A patch approval's prompt as plain text (design note s6): who proposes it against which revision, its reason, why it needs
    /// a person, where the run continues, and the changes as YAML, at most <see cref="MaxPatchPrompt"/> bytes, with no control
    /// characters but line breaks. A library override's approval keeps the core's reason.
    /// </summary>
    static string PatchPrompt(OpenWait wait)
    {
        if (wait.Patch is not { } patch)
            return wait.Reason;
        var by = patch.ProposedBy.StepId ?? "an agent";
        var head = new StringBuilder()
            .Append(wait.FromChild ? $"{by} (in the child run of {wait.StepId})" : by)
            .Append($" proposes a change to the plan (revision {patch.BaseRevision.ToString(CultureInfo.InvariantCulture)}).\n")
            .Append($"Reason: {OneLine(patch.Reason ?? "none given")}\n")
            .Append($"Needs approval: {OneLine(wait.Reason)}\n")
            .Append($"Continues at: {patch.ResumeAt ?? (wait.FromChild ? "where the run was" : "the proposer's route")}\n")
            .Append("Changes:\n").ToString();
        var changes = string.Join('\n', patch.Changes.SelectMany(op => YamlBlocks.Item(OpNode(op))).Select(Plain));
        const string Cut = "\n... (cut: the full patch is in the run's record)";
        if (Encoding.UTF8.GetByteCount(head) + Encoding.UTF8.GetByteCount(changes) > MaxPatchPrompt)
        {
            var room = MaxPatchPrompt - Encoding.UTF8.GetByteCount(head) - Encoding.UTF8.GetByteCount(Cut);
            var length = Math.Min(changes.Length, Math.Max(0, room));
            while (length > 0 && Encoding.UTF8.GetByteCount(changes.AsSpan(0, length)) > room)
                length--;
            if (length > 0 && char.IsHighSurrogate(changes[length - 1]))
                length--;
            changes = changes[..length] + Cut;
        }

        return head + changes;
    }

    static string OneLine(string text) => Plain(string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)));

    static string Plain(string text) => string.Concat(text.Where(c => c == '\n' || !char.IsControl(c)));

    /// <summary>A patch operation as the patch document writes it (docs/03 section 10.2).</summary>
    static YMap OpNode(PatchOp op)
    {
        var at = op.Location;
        var entries = new List<KeyValuePair<YScalar, YNode>>();
        void Add(string key, YNode value) => entries.Add(new(new YScalar(key, true, at), value));
        void Text(string key, string? value)
        {
            if (value is not null)
                Add(key, new YScalar(value, false, at));
        }

        Text("op", op.Op);
        Text(op.Op == "insert" ? op.Position ?? "after" : "target", op.Target);
        if (op.Step is not null)
            Add("step", op.Step);
        Text("field", op.Field);
        if (op.Value is not null)
            Add("value", op.Value);
        Text("on_other", op.OnOther);
        Text("branch", op.Branch);
        return new YMap(entries, at);
    }
}
