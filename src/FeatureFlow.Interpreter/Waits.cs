using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using FeatureFlow.Interpreter.Wire;
using FeatureFlow.Model;
using FeatureFlow.Model.Plans;
using FeatureFlow.Model.Yaml;

namespace FeatureFlow.Interpreter;

/// <summary>Where a person's answer (<see cref="RunCore.Route"/>) or override (<see cref="RunCore.RouteOverride"/>) goes.</summary>
public abstract record AnswerRoute;

/// <summary>
/// The same answer as the one the wait was answered with, or the same override as the one applied with its id: succeeds
/// without a second effect (LOG 58). An override's keeps the result it was first applied with.
/// </summary>
public sealed record Duplicate(string? Result = null) : AnswerRoute;

/// <summary>Refused: a conflicting answer, a question that timed out, an answer of the wrong kind, or one the run would not apply.</summary>
/// <remarks><see cref="Confirm"/> is set where the person may go on by confirming what the action would do now.</remarks>
public sealed record Refused(string Error, Impact? Confirm = null) : AnswerRoute
{
    [return: NotNullIfNotNull(nameof(error))]
    public static implicit operator Refused?(string? error) => error is null ? null : new Refused(error);
}

/// <summary>Accepted: the core input the answer stands for, which <see cref="RunCore.Answer"/> applies.</summary>
public sealed record Applies(RunInput Input) : AnswerRoute;

/// <summary>A session's submission (docs/04 section 4.4): the shell imports the session's files first, then gives them to <see cref="RunCore.Answer"/>.</summary>
public sealed record Submits(string StepId) : AnswerRoute;

/// <summary>
/// A library override (docs/08 section 5.2): the shell stores <see cref="Content"/> for <see cref="Item"/> (an activity), the
/// core applies it as <see cref="LibraryOverridden"/>, and <see cref="RunCore.Override"/> records it with the stored result.
/// </summary>
public sealed record StoresLibrary(string Item, string Content) : AnswerRoute;

/// <summary>What <see cref="RunCore.Override"/> did: refused with <see cref="Error"/>, or applied (or a duplicate) with the reply's <see cref="Result"/>, and whether an abort asked for the run's open pull requests to be closed.</summary>
public sealed record OverrideOutcome(string? Error, string Result = "", bool ClosePullRequests = false);

/// <summary>
/// One routing for every human wait (docs/04 section 4): gates, agents' questions, interventions, patch approvals and
/// breakpoints open here, are answered through <see cref="Route"/> and <see cref="Answer"/>, and close here, each close kept
/// in <see cref="RunState.Closed"/> and each change in <see cref="RunState.WaitChanges"/> for the shell's records. The update
/// validator calls <see cref="Route"/> alone; the handler calls <see cref="Answer"/>, which routes the same way, so the two
/// cannot disagree.
/// </summary>
public sealed partial class RunCore
{
    /// <summary>The answers to a patch approval.</summary>
    public static readonly IReadOnlyList<string> PatchChoices = ["approve", "reject"];

    /// <summary>
    /// Where an answer goes, without changing anything: a duplicate, refused with the reason, the input to apply, or a session
    /// submission to import first. <paramref name="submitting"/>: the shell is importing a submission to this wait now.
    /// </summary>
    public AnswerRoute Route(AnswerArgs a, bool submitting = false)
    {
        if (State.Closed.LastOrDefault(c => c.Id == a.WaitId) is { } closed)
        {
            if (closed.How == WaitEnds.Answered)
                return closed.Key == Key(a) ? new Duplicate() : new Refused($"conflict: {a.WaitId} was already answered ({closed.Key})");
            if (closed.Kind == WaitKind.Question)
                return new Refused(closed.How == WaitEnds.TimedOut
                    ? $"timed out: the agent has carried on without an answer to {a.WaitId}"
                    : $"step ended: {closed.StepId} stopped running before {a.WaitId} was answered, so no agent is left to read it");
        }

        if (State.Status != RunStatus.Running)
            return new Refused($"the run has ended ({State.Status.Name()})");
        if (State.Waits.FirstOrDefault(w => w.Id == a.WaitId) is not { } wait)
            return new Refused($"no wait is open as {a.WaitId}");

        RunInput input;
        switch (wait.Kind)
        {
            case WaitKind.Question:
                if (string.IsNullOrWhiteSpace(a.Outcome))
                    return new Refused($"{a.WaitId} is a question: answer with text");
                return new Applies(new QuestionAnswered(a.WaitId, a.Outcome));
            case WaitKind.Gate:
                var step = StepById(wait.StepId);
                if (wait.Session && step is not null)
                {
                    if (SessionAnswerError(a, step, submitting) is { } refused)
                        return new Refused(refused);
                    if (a.Revision is not null)
                        return new Submits(step.Id);
                }
                else if (a.Revision is not null)
                    return new Refused($"{a.WaitId} is not an open session of run {Run.Id}: nothing to submit");

                if (a.Outcome is null)
                    return new Refused($"{a.WaitId} is a gate: answer with an outcome");
                if (step is { Decision.Session: null } && ArtifactsMissing(a, step) is { } missing)
                    return new Refused(missing);
                // An answer's artifacts (a person's triage, LOG 202) become the decision step's, as a completed step's do.
                input = new DecisionAnswered(wait.StepId, a.Outcome, a.Artifacts, a.Actor);
                break;
            case WaitKind.PatchApproval:
                if (a.Action is not ("approve" or "reject"))
                    return new Refused($"{a.WaitId} is a patch approval: answer {Or(PatchChoices)}");
                input = new PatchAnswered(a.WaitId, a.Action == "approve", a.Actor);
                break;
            default:
                // A breakpoint's continue may come as its outcome (ff run answer <run> <wait> continue).
                var choices = Recoveries.For(wait.Kind);
                var name = wait.Kind == WaitKind.Breakpoint ? a.Action ?? a.Outcome : a.Action;
                if (!choices.Contains(name) || Recoveries.Parse(name) is not { } kind)
                    return new Refused($"{a.WaitId} is a{(wait.Kind == WaitKind.Breakpoint ? " breakpoint" : "n intervention")}: answer {Or(choices)}");
                input = new InterventionAnswered(a.WaitId,
                    new Recovery(kind, a.StepId, a.CleanUp, a.Attempts, a.Status is null ? null : RunStatuses.Parse(a.Status), a.BeyondHardCeiling, a.Reason, a.Skips));
                break;
        }

        return InputError(input) is { } refusal ? refusal : new Applies(input);
    }

    /// <summary>
    /// Routes an answer and applies it: the wait closes as answered, with the answer's key, actor and reason, the timeline says
    /// who answered and why, and the run context keeps it for the next agent (docs/04 section 3.5). A submission
    /// (<see cref="Submits"/>) needs the files the shell imported as <paramref name="imported"/>. A duplicate changes nothing.
    /// </summary>
    public ApplyResult Answer(AnswerArgs a, IReadOnlyDictionary<string, string>? imported = null)
    {
        RunInput input;
        switch (Route(a))
        {
            case Duplicate:
                return ApplyResult.Ok;
            case Refused r:
                return ApplyResult.Refused(r.Error);
            case Submits when imported is null:
                return ApplyResult.Refused($"{a.WaitId}: a submission's files are imported by the run before it is answered");
            case Submits s:
                input = new DecisionAnswered(s.StepId, a.Outcome!, imported, a.Actor);
                break;
            case Applies p:
                input = p.Input;
                break;
            default:
                throw new InvalidOperationException("unknown route");
        }

        var wait = State.Waits.First(w => w.Id == a.WaitId);
        var said = $"{Key(a)} {By(a.Actor, a.Reason)}";
        // A person's answer and their reason go into the run context for the next agent; a question's answer is its agent's alone.
        var answered = wait.Kind == WaitKind.Question ? null : $"{Describe(wait).Type} at {wait.StepId}: {said}";
        var execution = Executions(wait.StepId);
        var result = Apply(input);
        if (!result.Accepted)
            return result;
        var at = State.Closed.FindLastIndex(c => c.Id == a.WaitId);
        if (at >= 0)
            State.Closed[at] = State.Closed[at] with { Key = Key(a), Actor = a.Actor, Reason = a.Reason };
        if (answered is null)
            Trace(new TraceEntry("question_answered", wait.StepId, $"{a.WaitId} by {a.Actor}") { WaitId = a.WaitId, Actor = a.Actor });
        else
        {
            Trace("answered", a.WaitId, said);
            AddContext(ContextKinds.Answer, wait.StepId, execution, answered);
        }

        return result;
    }

    /// <summary>What an answer is compared by: a decision's outcome or a question's text, else the action with its arguments.</summary>
    public static string Key(AnswerArgs a) =>
        a.Outcome ?? string.Join(" ", new[] { a.Action, a.StepId, a.CleanUp ? "clean_up" : null, a.Attempts > 0 ? a.Attempts.ToString(CultureInfo.InvariantCulture) : null, a.Status,
                a.Skips is { Count: > 0 } ? "skips " + string.Join(", ", a.Skips) : null }
            .Where(x => x is not null));

    /// <summary>Why the core would refuse an answer's input now, or null.</summary>
    Refused? InputError(RunInput input) => input switch
    {
        DecisionAnswered d => GateAnswerError(d, out _),
        InterventionAnswered i => RecoveryError(i, out _),
        _ => null,
    };

    /// <summary>Why an answer to the gate at a step would be refused, or null.</summary>
    string? GateAnswerError(DecisionAnswered a, out OpenWait? wait)
    {
        wait = State.Waits.FirstOrDefault(w => w.Kind == WaitKind.Gate && w.StepId == a.StepId);
        if (wait is null || StepById(a.StepId) is not { } step)
            return $"no decision is open at {a.StepId}";
        if (IsActionDecision(wait))
            return ActionAnswerError(a, wait);
        return step.DeclaredOutcomes.Any(o => o.Name == a.Outcome)
            ? SessionArtifactsError(step, a)
            : $"{a.StepId}: '{a.Outcome}' is not a declared outcome ({string.Join(", ", step.DeclaredOutcomes.Select(o => o.Name))})";
    }

    /// <summary>
    /// An answer to a gate with no session gives the artifacts its outcome promises (a person's triage, LOG 248); a session's
    /// gate is submitted from its commit instead.
    /// </summary>
    static string? ArtifactsMissing(AnswerArgs a, Step step)
    {
        var missing = Promised(step, a.Outcome!).Where(n => a.Artifacts?.ContainsKey(n) != true).ToList();
        return missing.Count == 0 ? null : $"{a.WaitId}: '{a.Outcome}' must give artifact {string.Join(", ", missing)}";
    }

    static string Or(IReadOnlyList<string> choices) =>
        choices.Count < 2 ? string.Join("", choices) : $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}";

    // ---- Opening and closing ----------------------------------------------------------------------

    OpenWait AddWait(OpenWait wait)
    {
        State.Waits.Add(wait);
        State.WaitChanges.Add(new WaitChange(wait, true));
        // Every kind of wait is reminded, questions included (LOG 403).
        if (Options.ReminderInterval is { } interval)
            outbox.Add(new ArmReminder(wait.Id, 1, interval));
        return wait;
    }

    void RemoveWait(OpenWait wait, string how)
    {
        State.Waits.Remove(wait);
        State.Closed.Add(new ClosedWait(wait.Id, wait.Kind, wait.StepId, how));
        State.WaitChanges.Add(new WaitChange(wait, false));
    }

    /// <summary>Closes a wait no one answered, on the timeline and for the shell.</summary>
    void CloseWaitFor(OpenWait wait, string how)
    {
        RemoveWait(wait, how);
        Trace("wait_closed", wait.StepId, wait.Id);
        outbox.Add(new CloseWait(wait.Id, wait.StepId));
    }

    /// <summary>
    /// A step stops running, however it ended (completed, failed, cannot answer, interrupted, cancelled, or waiting at its
    /// action's gate): its questions close, since no agent is left to read the answer (LOG 361). Returns whether it was running.
    /// </summary>
    bool LeaveInFlight(string stepId)
    {
        foreach (var question in State.Waits.Where(w => w.Kind == WaitKind.Question && w.StepId == stepId).ToList())
            RemoveWait(question, WaitEnds.StepEnded);
        return State.InFlight.Remove(stepId);
    }

    /// <summary>
    /// The timers and reminders the open waits need, for a shell starting again after a hand-over: each deadline, and each
    /// wait's next reminder a whole interval from now, so it may come up to one interval late (LOG 402).
    /// </summary>
    public IReadOnlyList<Command> Timers() =>
    [
        .. State.Waits.Where(w => w.Deadline is not null).Select(w => new ArmTimer(w.Id, w.Deadline!.Value)),
        .. Options.ReminderInterval is { } interval ? State.Waits.Select(w => new ArmReminder(w.Id, w.Reminders + 1, interval)) : [],
    ];

    /// <summary>
    /// A wait's reminder is due (docs/04 section 4): only the next reminder of a wait still open counts, so a repeated or late
    /// one, or a closed wait's, does nothing. It is traced <c>reminded</c> on the wait for the notifier, and the next is armed.
    /// </summary>
    ApplyResult Remind(ReminderDue r)
    {
        var at = State.Waits.FindIndex(w => w.Id == r.WaitId);
        if (at < 0 || State.Waits[at].Reminders != r.Number - 1 || Options.ReminderInterval is not { } interval)
            return ApplyResult.Ok;
        State.Waits[at] = State.Waits[at] with { Reminders = r.Number };
        Trace(new TraceEntry("reminded", r.WaitId, r.Number.ToString(CultureInfo.InvariantCulture)) { Reminder = r.Number });
        outbox.Add(new ArmReminder(r.WaitId, r.Number + 1, interval));
        return ApplyResult.Ok;
    }

    // ---- Questions (docs/04 section 3.4; LOG 93 as amended by LOG 364) --------------------------------

    ApplyResult OpenQuestion(QuestionOpened q)
    {
        if (State.Waits.Any(w => w.Id == q.QuestionId) || State.Closed.Any(c => c.Id == q.QuestionId))
            return ApplyResult.Ok;
        if (StepById(q.StepId) is null || !State.InFlight.Contains(q.StepId) || q.StepKey != StepKey(q.StepId, Record(q.StepId).Executions))
            return ApplyResult.Refused($"{q.StepId} is not running as {q.StepKey}: question {q.QuestionId} is not held");
        var deadline = q.At + q.Timeout;
        AddWait(new OpenWait(q.QuestionId, WaitKind.Question, q.StepId, null, q.Text)
        {
            StepKey = q.StepKey,
            Options = q.Options.ToList(),
            Deadline = deadline,
        });
        outbox.Add(new ArmTimer(q.QuestionId, deadline));
        return ApplyResult.Ok;
    }

    ApplyResult AnswerQuestion(QuestionAnswered q)
    {
        if (State.Waits.FirstOrDefault(w => w.Id == q.WaitId && w.Kind == WaitKind.Question) is not { } wait)
            return ApplyResult.Refused($"no question is open as {q.WaitId}");
        RemoveWait(wait, WaitEnds.Answered);
        return ApplyResult.Ok;
    }

    /// <summary>On timeout the agent is told no answer came, and carries on (docs/04 section 3.4; LOG 18). A timer for a closed wait does nothing.</summary>
    ApplyResult TimerFired(WaitTimerFired t)
    {
        if (State.Waits.FirstOrDefault(w => w.Id == t.WaitId) is { Kind: WaitKind.Question, Deadline: { } deadline } question && t.At >= deadline)
        {
            RemoveWait(question, WaitEnds.TimedOut);
            Trace("question_timed_out", question.StepId, question.Id);
        }

        return ApplyResult.Ok;
    }

    // ---- Records ----------------------------------------------------------------------------------

    /// <summary>
    /// The waits opened and closed since the shell last recorded, drained: each to record, opened with its description or
    /// closed, leaving out one that opened and closed in between, since no one saw it; and each question that closed answered or
    /// timed out, whose record the agent endpoint long-polls for its answer (docs/04 section 3.4).
    /// </summary>
    public (IReadOnlyList<WaitShown> Waits, IReadOnlyList<QuestionClosed> Questions) TakeWaitChanges()
    {
        var changes = State.WaitChanges.ToList();
        State.WaitChanges.Clear();
        var waits = new List<WaitShown>();
        var questions = new List<QuestionClosed>();
        foreach (var (wait, opened) in changes)
        {
            if (!changes.Any(c => c.Wait.Id == wait.Id && c.Open != opened))
                waits.Add(new WaitShown(wait.Id, wait.StepId, opened ? Describe(wait) : null));
            if (!opened && wait.Kind == WaitKind.Question && State.Closed.LastOrDefault(c => c.Id == wait.Id) is { How: WaitEnds.Answered or WaitEnds.TimedOut } closed)
                questions.Add(new QuestionClosed(wait.Id, wait.StepKey!, wait.Reason, wait.Options ?? [], closed.How == WaitEnds.Answered, closed.Key));
        }

        return (waits, questions);
    }

    /// <summary>The open waits, for the workflow's query.</summary>
    public IReadOnlyList<WaitView> WaitViews() => State.Waits.Select(w => new WaitView(w.Id, w.Kind.ToString(), w.StepId, w.Reason)).ToList();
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
        var level = Plan.Document.Level ?? "run";
        var step = StepById(wait.StepId);
        var kind = wait.Kind.Name();
        var consumed = wait.Kind == WaitKind.Gate && step is not null ? Consumed(step.Id).Where(c => !c.LedgerView).ToList() : null;
        return wait.Kind switch
        {
            WaitKind.Gate when step?.Form == StepForm.Action => new(kind, ActionDecisionTypeOf(step.Id) ?? $"{level}.decision", ActionChoices(wait), wait.Reason, consumed,
                ActionChoices(wait).Where(c => c is ActionDecisions.Reject or ActionDecisions.MergeAnyway).ToList()),
            WaitKind.Gate => new(kind, step?.Decision?.Type ?? $"{level}.decision", step?.DeclaredOutcomes.Select(o => o.Name).ToList() ?? [], GatePrompt(wait, step), consumed,
                step?.DeclaredOutcomes.Where(o => o.Class == OutcomeClass.Failure).Select(o => o.Name).ToList() ?? []),
            WaitKind.Question => new(kind, $"{level}.question", wait.Options ?? [], wait.Reason),
            WaitKind.PatchApproval => new(kind, $"{level}.patch_approval", PatchChoices, PatchPrompt(wait), Patch: PatchOf(wait)),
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
        var record = State.Steps.GetValueOrDefault(wait.StepId);
        var step = StepById(wait.StepId) is { ConsumesAttempts: true } s && record is not null ? s : null;
        var said = State.Context.LastOrDefault(c => c.Kind == ContextKinds.Summary && c.StepId == wait.StepId)?.Text;
        var sentBack = State.Context.Where(c => c.Kind == ContextKinds.RetryCause && c.StepId == wait.StepId)
            .Select(c => new SentBackInfo(c.Execution, c.ByStep, c.Outcome, c.Text)).ToList();
        return new WaitCauseInfo(wait.StepId, wait.Outcome, wait.Reason, said, step is null ? null : record!.AttemptsUsed,
            step is null ? null : Allowance(step) + record!.AttemptsGranted, sentBack);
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
            return RenderPrompt(step.Id, prompt.Text) is { Length: > 0 } text ? text : wait.Reason;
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
        var changes = string.Join('\n', patch.Changes.SelectMany(op => Item(OpNode(op))).Select(Plain));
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

    /// <summary>A node as block YAML text, as <see cref="Lines"/> writes it.</summary>
    public static string BlockYaml(YNode node) => string.Join('\n', Lines(node));

    /// <summary>A node as block YAML lines: maps as <c>key: value</c>, lists as <c>- item</c>, nested two spaces in.</summary>
    static IEnumerable<string> Lines(YNode node) => node switch
    {
        YMap { Entries.Count: > 0 } m => m.Entries.SelectMany(e => Nested(Scalar(e.Key) + ":", e.Value)),
        YSeq { Items.Count: > 0 } q => q.Items.SelectMany(Item),
        _ => [Scalar(node)],
    };

    static IEnumerable<string> Nested(string head, YNode value) =>
        Lines(value).ToList() is var lines && Simple(value) ? [$"{head} {lines[0]}"] : [head, .. lines.Select(l => "  " + l)];

    static IEnumerable<string> Item(YNode value)
    {
        var lines = Lines(value).ToList();
        return [$"- {lines[0]}", .. lines.Skip(1).Select(l => "  " + l)];
    }

    static bool Simple(YNode node) => node is not (YMap { Entries.Count: > 0 } or YSeq { Items.Count: > 0 });

    static string Scalar(YNode node) =>
        node is YScalar { IsNull: false } s && PlainScalar().IsMatch(s.Text) && !ReservedScalars.Contains(s.Text) ? s.Text : YamlWriter.Write(node);

    static readonly HashSet<string> ReservedScalars = new(StringComparer.OrdinalIgnoreCase) { "true", "false", "null", "yes", "no", "on", "off", "y", "n" };

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_./-]*(:[A-Za-z0-9_./-]+)*$")]
    private static partial System.Text.RegularExpressions.Regex PlainScalar();

    string NewWaitId(string kind) => $"{kind}-{State.NextWaitNumber++}";

    ApplyResult OpenSession(GateSessionOpened s)
    {
        var at = State.Waits.FindIndex(w => w.Id == s.WaitId && w.Kind == WaitKind.Gate);
        if (at < 0)
            return ApplyResult.Refused($"no gate is open as {s.WaitId}");
        State.Waits[at] = State.Waits[at] with { Session = true };
        return ApplyResult.Ok;
    }

    /// <summary>The open decision a running action raised, if any.</summary>
    OpenWait? ActionDecisionOf(string stepId) =>
        State.Waits.FirstOrDefault(w => w.Kind == WaitKind.Gate && w.StepId == stepId && StepById(stepId)?.Form == StepForm.Action);

    /// <summary>Whether a wait is a decision an action raised: its step goes on running while it is open.</summary>
    bool IsActionDecision(OpenWait wait) => wait.Kind == WaitKind.Gate && StepById(wait.StepId)?.Form == StepForm.Action;

    /// <summary>The type of the decision a step's action raises, at the run's level: its descriptor's <see cref="ActionDescriptor.GateType"/>.</summary>
    public string? ActionDecisionTypeOf(string stepId) => StepById(stepId)?.Descriptor?.GateType(Plan.Document.Level ?? "run");

    /// <summary>The state of the latest decision a step's execution raised: null when none, <c>open</c>, or the answer given.</summary>
    public string? ActionDecisionState(string stepId) =>
        ActionDecisionOf(stepId) is not null ? "open" : State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer;

    /// <summary>Who gave the answer <see cref="ActionDecisionState"/> says, or null while there is none.</summary>
    string? ActionDecisionActor(string stepId) => State.Steps.GetValueOrDefault(stepId)?.Current?.ActionAnswer is null
        ? null
        : State.Closed.LastOrDefault(c => c.Kind == WaitKind.Gate && c.StepId == stepId && c.How == WaitEnds.Answered)?.Actor;

    /// <summary>The choices that answer an action's decision.</summary>
    static IReadOnlyList<string> ActionChoices(OpenWait wait) => wait.Options ?? ActionDecisions.Choices;
}
