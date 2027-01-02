# Engine mechanisms

Status: draft, 2026-10-31.

This document owns the contract of every step the engine provides: the agent
step, decisions, and the engine actions. Syntax is in `docs/03`; terms in
`docs/01`; who may do what in `docs/05`; the providers these steps call in
`docs/06`.

Every mechanism here passes the guardrail test in reverse: it is something a
workflow may use, and it carries no delivery policy of its own (P1, P2). Where
a mechanism has a choice to make, the choice is an input with a default, and
the standard library's templates set it.

---

## 1. Rules every step follows

| Rule | Detail |
|---|---|
| Contract | Each step's inputs, outcomes with classes, required providers, idempotency, limits, artifacts and audit events are stated here |
| Idempotency | Every step has a key: a hash of run id, step id, execution number and its stable inputs. A remote object the engine creates carries a hidden marker (a branch suffix, a pull request body comment, a commit trailer, a tracker label), so a retry finds and adopts it instead of creating a duplicate |
| Repository manifest | A step that touches a repository reads `feature-flow.yaml` from the branch when it starts and records the hash (RW11). The `library` section is read from the default branch only (`docs/07` section 4) |
| Errors | Provider errors are classified as infrastructure (retried with backoff, free) or work (routed by outcome) (`docs/06`). A step may reclassify because it knows the intent: an agent that ran out of time is a work result |
| Cannot answer | When a step cannot produce a trustworthy outcome (no manifest, a checkout not at the expected commit, results it cannot parse, a missing capability), it raises an **intervention** instead of guessing an outcome (P11, from FF). An action no handler or provider can serve is one: an action runs through its handler against the providers the run uses (a dry run's are its `dry_run` instances, `docs/07` section 5), and with no handler, or no configured provider of a type it needs, the step cannot answer rather than being retried for ever (LOG 352) |
| Waiting | No step waits on human or external time inside a provider call. Human waits are durable workflow waits; external waits poll inside one long-running, heartbeating activity, or wake on an inbound event and then confirm by reading (`docs/02`) |
| Cost | Every step records tokens, model and compute time |
| Audit | Every step records its start, each attempt, each resume, and its outcome in the run timeline |
| Nothing to do | An action that finds nothing to do ends with its usual outcome, so the route is the same, and records why beside it; the console shows the step as skipped, with the reason. These can: `analysis.run` (no analyser set up), `ci.checks` (no CI, or no check on the commit), `scm.catch_up` (the work branch already contains the parent) and `artifact.publish` (the default branch already holds the files). A step a person skips (`docs/05` section 5) is something else: it never runs |

---

## 2. Catalogue

| Family | Step | Outcomes (class) |
|---|---|---|
| Agent | Agent step | Declared |
| Human | Decision | Declared |
| Composition | `run.child` | `completed` (success), `partial`, `rejected`, `failed` (failure) |
| Planning | `plan.expand` | `expanded` (success) |
| Source control | `scm.catch_up` | `updated` (success), `conflict` (blocked) |
| | `scm.pull_request` | `ready` (success) |
| | `scm.merge` | `merged` (success), `base_moved` (blocked), `checks_failed` (failure), `declined` (failure) |
| | `scm.revert` | `opened` (success) |
| Waiting | `ci.checks` | `passed` (success), `failed` (failure) |
| | `wait.condition` | `met` (success), `unmet` (failure) |
| Testing and analysis | `test.run` | `passed` (success), `failed` (failure), `baseline_failed` (blocked) |
| | `test.integration` | `passed` (success), `failed` (failure) |
| | `analysis.run` | `passed` (success), `failed` (failure) |
| Evidence | `artifact.validate` | `valid` (success), `invalid` (failure) |
| Findings | `findings.record` | `recorded` (success), `unavailable` (blocked) |
| | `findings.triage` | `applied` (success), `invalid` (failure) |
| Repository | `repo.inspect` | `inspected` (success) |
| Artifacts | `artifact.import` | `imported` (success) |
| | `artifact.publish` | `published` (success), `conflict` (blocked) |
| Tracker | `tracker.update` | `done` (success), `not_found` (failure) |
| Delivery | `delivery.report` | `complete` (success), `partial` (failure) |

Nineteen actions, down from forty step kinds in the first design. A plan naming
any other action, `notify.send` included (never built; removed, LOG 342), is
refused at load as an unknown action.

Each action is one entry of the action registry (`ActionRegistry.Default`,
`src/FeatureFlow.Model/Actions.cs`), which every part of the engine reads; no
other table is keyed by action name (F10). An entry holds:

| Field | Holds | Read by |
|---|---|---|
| Outcomes | Each outcome and its class, as in the table above | Loading: route resolution and check 7 |
| Outputs | The outputs the action publishes, with their types (`docs/03` section 5.4); none listed means any name, typed `dyn` | Check 5, the core's output check |
| Inputs | The input schema: each input's kind (`string`, `boolean`, `array`, `map`, `duration`), allowed values, least duration, and the library item type of a reference input (`run.child`'s `template`, `scm.pull_request`'s `body`); a rule across inputs (`wait.condition` takes exactly one condition; `findings.triage`'s `states`) | Check 31: literals at load, evaluated values at step start for every action, `run.child` and `plan.expand` included, before anything is started (LOG 359, 488); reference resolution (check 19) |
| Needs | The provider types it needs (`docs/06` section 1), and those an input adds when a step sets it: `wait.condition`'s `pull_request` and `checks` conditions need a code host, `tracker` a tracker (LOG 489) | Check 21 |
| Handling | Who carries it out: the engine's handler, bound by name (LOG 357), so the descriptor stays data in `Model` and the handler lives in the engine; a test adds an action as one entry, both together (`EngineActions.Register`, LOG 357); the run itself for `run.child` (a child workflow) and `plan.expand` (a patch) | Dispatch; a test that the handlers' names equal the engine-handled entries |
| Evidence | The evidence type it makes, indexed when the step does not declare it (LOG 180) | The artifact index; std's validators |
| Waits between reads | Whether it may wait on the outside world, so a hand-over interrupts it (LOG 139) | The hand-over |
| Raises gate | The type suffix of the decision it raises while it runs: `scm.merge`'s `<level>.merge_action` (section 4.5) | Check 16, the effective policy view, the core |
| Counts races | Whether a lost race counts against the race allowance rather than attempts: `scm.merge` (LOG 61) | The core |
| Opens pull request | The pull request it opens, as its `pull_request` output: the run's work in a repository (`scm.pull_request`), which later actions there act on, or a publication (`artifact.publish`) (LOG 385) | An action's scope (work only); closing the run's pull requests on abort (both) |

An outcome a plan leaves unrouted is refused at load whatever the action
(check 7); none escalates by default but `attempts_exhausted` (L6, LOG 263).
What went:

| First design | Now |
|---|---|
| `review.run`, `fix.verify`, `findings.evaluate_readiness` | Agent steps with reviewer and fixer roles, `findings.record` and `findings.triage`, and route guards on the `findings` namespace. Assembled by library fragments (RW5) |
| `human.gate`, `human.session`, `policy.auto_approve`, `delivery.gate` | The decision (section 4) |
| `plan.replan`, `plan.validate` | Planning authority on an agent step (section 6.1); validation is part of applying a patch |
| `scm.create_branch` | The engine creates a run's work branch the first time a step touches the repository |
| `scm.open_pr`, `scm.update_pr` | `scm.pull_request` |
| `scm.merge_base_forward` | `scm.catch_up` |
| `ci.trigger`, `ci.read_results` | `test.run` with a tier delegated to CI |
| `wait.for_state` | `wait.condition` |
| `test.run_tiers`, `test.run_composition` | `test.run`, `test.integration` |
| `delivery.deploy_order`, `delivery.deploy`, `delivery.gate` | A `for_each` chain of `scm.merge` steps (`docs/03` section 8.2), a decision, and `delivery.report` (RW15) |
| `tracker.create`, `.update`, `.transition`, `.link`, `.comment` | `tracker.update`, plus declarative `tracker` on any step |
| `artifact.bundle` | Nothing: a step consumes several artifacts, and a validator takes several subjects |

---

## 3. The agent step

Runs an agent with a role and a task, in a sandbox, and verifies what it
reports.

| Element | Detail |
|---|---|
| Form | Activity on an agent worker, routed to a task queue by the role's required capabilities |
| Inputs | `agent` settings and `with` bindings (`docs/03` section 2.2) |
| Requires | Sandbox, agent runtime and VCS providers. Hooks and session resume where the role requires them |
| Outcomes | Declared |
| Idempotency | Re-attach to the sandbox by key; resume the agent session by its recorded reference |
| Limits | Engine defaults: attempts 3, timeout 4 hours, correction turns 2. `limits.timeout` runs from the step's first attempt, kept in the record store, and time the step spends on an open question does not count toward it (the deadline moves out by that time; LOG 106). At the deadline the session is stopped, its commits kept on the hidden reference, and the attempt fails as a work error, "ran out of time"; a retry after the activity's own timeout finds the deadline passed and fails the same way |
| Artifacts | In: the rendered task, skills, consumed artifacts, the run context. Out: declared artifacts, each session's prompt and transcript (indexed as `prompt:<n>` and `transcript:<n>` for people to read, never consumed by a parent run; LOG 393), the record of files opened, the session reference |

### 3.1 Lifecycle of an attempt

The worker heartbeats from the first of these to the last, so a slow part, such
as a long `setup` command, never makes Temporal start the step again. Only a
worker that is gone does, after the 30 second heartbeat timeout.

1. **Prepare.** Create or re-attach the sandbox from the repository manifest's
   `environment.image` (LOG 440);
   check out the work branch (read-only if the role has no write access); run
   the manifest's `setup` commands; stage consumed artifacts and skills
   read-only, with a manifest listing them. A consumed
   artifact is staged under its name; one from another run has its source in
   front (`parent/<name>`, `root/<name>`, `child/<step id>/<name>`), so a step
   may consume one name from two runs, and no step may produce an artifact
   named `parent`, `root` or `child` (check 11; LOG 153). The manifest also
   gives the run's baseline commit and parent branch for the repository, and the
   agent's output folder. A step that consumes the reserved name
   `findings_ledger` is given the ledger's current view, every finding with its
   ledger id and state, in the shape of a findings report (LOG 63).
2. **Start.** Render the task, prepend the library's reporting preamble,
   why the step runs again and the run context (section 3.5), store it and
   index it as `prompt:<n>` (n the session's number), and start the agent
   runtime in the sandbox with the role's tools.
3. **Supervise.** About every 30 seconds, ask the VCS provider
   whether the working copy has new commits; if so, push them to the hidden
   work-in-progress reference. Serve hook calls, the engine tools (section 3.3)
   and questions. Record the session's live activity (below).
4. **Collect.** When the session ends, index its transcript as
   `transcript:<n>`, however it ended, so a failed attempt's transcript is
   listed too (LOG 393). When the agent reports, read its result from the
   runtime (the report is a hint; the read confirms, `docs/02`). Commit leftover
   changes.
5. **Verify.** Check the reported outcome is declared; check produced artifacts
   and outputs against their contracts; for a role with no write access, check
   nothing was committed. Each produced artifact is copied out once and its
   stored bytes checked against its type: format, schema or Markdown structure,
   and the type's validators (LOG 246). Return errors to the same session for up
   to `correction_turns` turns, one allowance for reports and artifacts. Still
   invalid: the attempt fails.
6. **After changes.** If the step committed, run the manifest's `after_changes`
   commands (formatters, generators) in the same sandbox and commit what they
   change as part of the step (from FF).
7. **Finish.** Refuse a step whose commits since it started (its own, the
   sandbox `checkpoint` tool's and the leftover commit alike) add or change a
   file at the checkout-relative path of an artifact it reported, such as
   `claims.yaml` at the checkout's root: an artifact lives only in the output
   folder, so the attempt fails, saying so, and the branch does not move
   (LOG 514). A path brought in by merging the parent, or deleted at the final
   commit, does not count. Move the work branch to the final commit, once. Record the
   summary for the run context.

**Live activity** (LOG 544, 545). While a session runs, the agent worker
records the agent's completed messages and tool calls, so a person can follow
the step before its transcript is stored. Each second it reads the session's
new output through the runtime (`docs/06` section 3.2), which returns the
completed events as entries; nothing new runs in the sandbox, and nothing the
agent controls writes records. The entries are appended as `activity` records,
tagged with the run, step, execution and session:

| Rule | Detail |
|---|---|
| Kinds | `message`, `reasoning`, `tool_started`, `tool_finished` (with whether it failed), `notice`, `error`; streamed pieces are never recorded, so a message shows once complete |
| Flush | At most every 2 seconds (`ActivityFlush`), and always when the session ends; each flush raises one `step_changed` change for the step. Best effort: a refused write is logged and its entries kept for the next flush (at most a session's cap), and never fails the step; a refused final flush loses only what the transcript holds anyway |
| Key | Run, step, execution, session and sequence, the entry's place among the session's entries from the start of its output. Any re-attach, by a new worker or the same one, reads the output again from the start and numbers it the same, so the store keeps each entry once |
| Caps per entry | Message 4,000 characters (head), reasoning 1,000, a tool call's summary 300 and arguments 2,000, its output 2,000 (tail), a notice or error 1,000 |
| Cap per session | 500 entries, then one `truncated` entry (sequence `int.MaxValue`) and nothing more; the transcript holds the rest |

### 3.2 Resume after an interruption

| What survived | What happens |
|---|---|
| The sandbox | The new worker re-attaches by key. Uncommitted files are kept. The runtime reloads the conversation from the recorded session reference. Nothing comes from the old worker's memory (Spike 3 found that dependency) |
| Nothing | A new sandbox, checked out at the hidden reference's last commit. A fresh session, told that the previous attempt was interrupted |

An activity attempt that Temporal gave up on while its worker still lived (a
machine that slept, say) shares the step's sandbox and token with the attempt
that took over. Each attempt records itself as the step's latest when it starts,
and one that is no longer the latest neither stops the agent, removes the
sandbox nor revokes the token.

A resume is free if the agent made progress since the last one (`docs/01`
section 4): a tool call or a pushed commit. After 5 stops in a row without
progress, or 20 in all, the step stops for a person (LOG 98). Only a transient
model error, a lost process or an unreachable engine stops a session resumably;
a 401 or 403 from the model stops the step for a person. A session that ends
with an error of the runtime's own is also taken as the model's refusal when
the engine's records show every model request of that session answered 401 or
403 by the model's upstream, whatever the runtime printed (LOG 499). When a
session ends refused and those records show no such answer, the engine itself
refused the step's token: the step still stops for a person, but says so rather
than naming a configuration fault. Commands in the sandbox are started and
polled, never awaited, so a long test run survives a worker restart.

### 3.3 The agent reporting contract

The engine serves a small set of tools to the agent through its MCP server
(Model Context Protocol, the standard way agent runtimes call external tools),
authenticated with a per-step token. The library's reporting preamble tells the
agent how to use them.

| Tool | Offered when | Effect |
|---|---|---|
| `report` | Always | The agent's result: one declared outcome, a short summary (at most 2 KB, used for the run context), outputs, and the paths of the artifacts it produced. May be called again to correct; the last call counts |
| `ask_human` | `limits.questions` is set | A question, with up to 4 suggested answers and optional context. Blocks until answered or timed out (section 3.4) |
| `checkpoint` | The role has write access | Commit now and have the engine push. A convenience; commit detection is the backstop |
| `inspect_plan`, `propose_patch` | The step has `planning` | Read the plan; stage a patch, which takes effect with the next accepted `report` (section 6.1) |

Every built-in runtime calls MCP tools, so the `report` tool is the only way to
report; the file fall-back for a runtime without MCP is removed (L5, LOG 448).
An agent that ends without reporting has failed its attempt.

A tool called with an argument of the wrong type answers with what was wrong,
and the agent may call it again; nothing is asked, committed or staged. Only an
engine that cannot be reached, or keeps failing, stops the session (`docs/02`
section 4.2).

A `report` with a `success` outcome must give every output the step declares,
each of its declared type (a `number` is whole). A missing or mistyped output
is an output contract error: the errors go back to the agent for correction
turns, like an invalid patch (LOG 76, 79). The interpreter's core refuses such
a report too, so one that reaches the workflow fails the attempt as a work error.

The agent worker checks a report when the `report` tool is called, so
correction turns happen inside the session: up to `correction_turns` rejections
each return the errors; the next fails the attempt and the agent is told to
stop (LOG 94).

### 3.4 Questions (`ask_human`)

From FF (RW14). The agent asks; the run opens a **question** decision
(`docs/01` section 7.1) and notifies; the agent's session waits, with its idle
and duration limits paused.

| Rule | Detail |
|---|---|
| Limit | `questions.max` per attempt (default 3). Past it, the tool tells the agent to use its judgement |
| Timeout | `questions.timeout` (default 24 hours, so a question left overnight can still be answered). On timeout the agent is told that no answer came, and carries on. The wait does not count toward `limits.timeout` (section 3), so a slow human never fails a step |
| Who answers | A human allowed by policy for the step's question decision type. Auto-resolution never answers a question |
| Durability | The open question lives in workflow state and the record store, not in worker memory. If the worker restarts, the sandbox and the waiting agent survive; the new worker re-attaches and serves the answer when it arrives. Spiked in SP2 (`docs/spikes/sp2-results.md`), except the re-attach, which the spike's harness did not exercise |

The run's core holds an open question as a wait of kind `question` on the running
step, answered through the API with free text like any other wait (section 4).
It is idempotent by the question's id; it is held only for the execution that
asked it; its timer is armed by the core and fired back to it, so a hand-over
re-arms it from the carried state; and it closes when its step stops running,
however the step ends (LOG 361). An answer after the timeout, or after the step
ended, is refused. A question never routes the plan: the agent reads the answer
(LOG 93 as amended by LOG 364).

### 3.5 Run context

The run keeps a **context**: what it has learned that the next agent should
know (from FF's `context.md`; LOG 405). The interpreter's core holds it in
the run's state, carried over a hand-over, as entries of three kinds:

| Kind | Added when | Text |
|---|---|---|
| `summary` | An agent step completes with a report summary | `<step> reported <outcome>: <summary>`, the summary at most 2 KB (LOG 19) |
| `answer` | A person answers a gate, an intervention, a breakpoint or a patch approval (not a question, whose answer is its agent's alone) | `<decision type> at <step>: <choice> by <actor>: <reason>`, or without `: <reason>` when the person gave none (LOG 502) |
| `retry_cause` | An attempt fails with a work error; or a step ends with an outcome that is not a success, with a summary, and routes to an agent step (LOG 513) | `attempt <n> of <step> failed: <reason>`, or `<step> ended <outcome>: <summary>`. An action's summary for an outcome that is not a success is `<step>: <outcome>: ` and what it found (its events), so `findings.triage`'s and `artifact.validate`'s `invalid` name the problems. An infrastructure retry is not a cause the agent can act on and is left out |

The core renders the context in Markdown (`## Run context`, then one bullet per
entry, oldest first) into the agent step's specification when the step starts,
and the agent worker writes it into the prompt between `## This step` and the
task, so it is in the stored prompt. A run keeps at most 64 entries, each at
most 4.5 KB (cut and marked `[...]`), so one entry, such as several people's
joined reasons or a long failure, cannot fill the rendering (LOG 433); the
rendering is at most 16 KB: the oldest entries are dropped first, with a line
saying how many. A child run starts with its parent's context as it was when
the child started, rendered first under `### From the parent run`. A step with
`context: none` (a reviewer) is given no context, only its task and consumed
artifacts.

A retry cause is addressed to the step that runs because of it. The core also
renders the causes addressed to the step since its last execution that ended
with a success-class outcome, under `## Why this step runs again`, which the
agent worker writes before the run context, so a cause outlasts a failed
attempt until the step succeeds; a step reads its own causes whatever its
`context`, since they are addressed to it, not the run's history (LOG 513).
A first execution, and one entered by a success, have none.

A person's instructions for a step (the `instruct` override, `docs/05`
section 5) are context entries of a fourth kind, `instruction`, text
`from <actor>: <text>`, addressed to the step with its current execution
count. They are rendered after the causes, under `## A person's instructions
for this step`, one bullet each, and last as causes do: until an execution
that read them ends with a success-class outcome. One given while the step
runs is for its next execution. They are the step's own: not in the run
context other steps read, and read by a step with `context: none` (LOG 573).

### 3.6 Outputs the engine publishes for every agent step

Besides the outputs the agent reports, the engine publishes these, so a route
can act on them (the engine itself never fails a step on them):

| Output | Meaning |
|---|---|
| `coverage_known` | Whether the record of files the agent opened is verified (from hooks or streamed tool calls) |
| `changed_files_unread` | How many files changed on the work branch since its parent the agent did not open |
| `commits` | How many commits the step added |

The standard review fragment routes a reviewer with `changed_files_unread > 0`
back for another attempt (`docs/08`); a specialised review need not.

`commits` counts from the work branch's revision at the step's start;
`changed_files_unread` counts files changed since the parent branch that no
`Read`, `Edit` or `Write` call seen by the hooks opened (LOG 99).

### 3.7 Write access and pushing

| Rule | Detail |
|---|---|
| Enforced twice | By the sandbox (a read-only checkout for `none`) and, where the runtime has hooks, by the engine on each tool call. Without hooks, the post-step check of what changed is the control |
| No push credential | The agent holds no code host credential; its checkout arrives as a Git bundle (`docs/06` section 3.13, LOG 95). The engine pushes |
| Hidden reference | While the step runs, pushes go to a reference that is not a branch, so no CI runs and no one sees half-finished work. A failed step's commits stay there for a retry |
| `push: false` | Nothing is pushed: scratch work |

---

## 4. Decisions

One mechanism for every human wait (`docs/01` section 7).

| Element | Detail |
|---|---|
| Form | A durable wait in the workflow. No timeout, except a question's (section 3.4). Reminded once per `notifications.reminder_interval` while open (below) |
| Inputs | `type`, `prompt`, `with`, optional `auto`, optional `session` (`docs/03` section 2.3) |
| Outcomes | Declared |
| Idempotency | By wait id. A recorded answer is never asked again: the same answer again succeeds and changes nothing, a different one is refused as a conflict |
| Audit | Opened, reminded and answered, with the authenticated actor, the choice and the person's reason (section 4.1) |

Every wait is held in the interpreter's core, and every answer goes through one
routing function (LOG 364). The update's validator asks it whether an answer
would be refused; the handler routes and applies with the same function, so the
two cannot disagree. It decides, in order:

| Question | Result |
|---|---|
| Was the wait answered? | The same answer: a duplicate. Another: refused as a conflict (LOG 58) |
| Did the wait close otherwise? | A question that timed out: refused as timed out, the agent has carried on. A question whose step ended: refused as its step ended, no agent is left to read the answer. Any other: refused, no wait is open |
| What kind of wait is it? | A **gate** (a decision step's, or the `merge_action` gate an action raises, section 4.5) takes an outcome; a **question** text; a **patch approval** `approve` or `reject`; an **intervention** a recovery action, a **breakpoint** `continue` or a recovery action (`docs/01` section 7.2) |
| Is it a session's gate? | The session's rules (section 4.4); a submission is imported by the run, then answered |
| Would the run apply it? | The core's own checks: a declared outcome, the artifacts the outcome promises, a recovery's target and ceilings |

A wait closes one way: answered; timed out (a question); its step ended (a
question, or an action's gate when the step fails or cannot answer); answered on
the code host (the `merge_action` gate, section 4.5); or withdrawn (its join
decided, but not a child's change to this run's plan; its step was skipped; or
the run ended). The closed waits are carried
across a hand-over with the rest of the core's state, so a repeated answer is
still a duplicate in the next run. The record store's wait record has kind
`gate`, `question`, `intervention`, `patch_approval` or `breakpoint`, the decision
type, the choices that answer it, those that need a person's reason (section
4.1) and the text to show (its `prompt`; "reason"
means only a person's, LOG 389); a gate's also names each artifact its step
consumes, with its key and its reference as the gate opened, the exact revisions
the person ratifies (LOG 394); wait ids are `gate-N`,
`intervention-N`, `breakpoint-N` and `patch_approval-N`, and a question's is the
id its agent's client gave it (LOG 360).

Every open wait, of every kind, questions included, is **reminded** while it is
open when the organisation sets `notifications.reminder_interval` (`docs/07`
section 3; no default, LOG 401, 403). The interval is fixed for a run when
it starts, in its policy. As a wait opens the core asks the shell to arm
reminder 1 after one interval; the shell only sleeps and gives the core the
reminder's number back. If the wait is still open and that is its next reminder,
the core counts it on the wait, writes `reminded` with the number on the
timeline (on the wait's id), and arms the next; otherwise, a repeated or late
reminder or a closed wait's, it does nothing. The core keeps no clock, so the
timer is relative: after a hand-over each open wait's next reminder is armed a
whole interval from the new run's start, up to one interval late (LOG 402).
The notifier sends each `reminded` entry whose wait is still open as the
`reminder` event, the decision request again with its number, once per wait and
number (`docs/06` section 3.10).

### 4.1 Answering

The API authenticates the person, checks organisation policy for the decision
type, records the answer, then delivers it to the workflow. The workflow trusts
the API (`docs/02`). A decision may be answered from chat where policy allows
that type. An answer gives an outcome or an action; the API refuses one with
both (400), so what it authorises is what the workflow acts on.

Every answer may carry the person's **reason** (a comment), and an abort must:
the API refuses one without (400), not the core, which trusts the API (LOG
391). A reason is required only where the choice routes the step as a failure,
merges without evidence or ends the run; the core names those choices on the
wait record (`reason_required`: a gate's outcomes of class `failure`, `reject`
and `merge_anyway` on an action's `merge_action` gate, `end` at an intervention or a breakpoint;
none at a patch approval or a question), so the API and the console read
the rule rather than repeat it (LOG 502). A grant beyond the hard ceiling also
needs a reason, which the core checks, since only it knows the ceilings (`docs/05`
section 5). Any other reason is optional, and
where none is given none is recorded or invented. A question's answer is its
text, which the agent reads (LOG 392). Two answers are given by the engine: a
chat button, which carries no words, answers with `answered with a <source>
button`, and a session's submission with no reason of its own with `submitted
<revision>`. The reason is not part of the answer's identity: the same choice in
other words is a duplicate, and people who answer the same way in different
words count together towards `min_count` (`docs/05` section 3.2), the delivered
answer carrying the reasons those who gave one gave (`ann: <reason>; cat:
<reason>`). The core records the reason on the closed wait, on the timeline
(`<choice> by <actor>: <reason>`, or `<choice> by <actor>` with none) and in the
run context (section 3.5).

### 4.2 Auto-resolution

If the step has `auto: <outcome>` and organisation policy allows
auto-resolution for the type, the decision resolves at once with that outcome,
recorded with actor `policy`. An automatic answer is not a person's signature:
where a later step needs a person's approval (for example a merge into the
default branch, `docs/05`), an automatic answer does not satisfy it.

A plan approval, a decision that `ratifies`, has no `auto`. It takes the outcome
that ratifies at once, by `policy`, where the organisation lets agents plan alone
at the run's level (`docs/05` section 6.1).

### 4.3 Interventions

The engine raises an intervention when a route escalates, when a step cannot
answer (section 1), or when a step's allowance runs out and the plan routes it
to escalate. The person answers with a recovery action: retry, go to a step
(optionally with `clean_up`), re-plan at a planning step, grant attempts, or
end the run (`docs/01` section 7.2). The intervention records what stopped the
step, so the answer is informed. Go to and re-plan may also be given on a
running run with no intervention open, as the overrides `go_to` and `replan`
(`docs/05` section 5), which cancel what is in flight first (LOG 572).

### 4.4 Interactive sessions

A decision with `session` prepares a workspace for a person to work in their
own agent tool (Claude Code, Copilot, an editor) on their own machine: a branch
in a named repository, draft files seeded from consumed artifacts, the context,
the prompt.

| Rule | Detail |
|---|---|
| Reaching it | A CLI (`ff session fetch`, `check`, `submit`) and the same as MCP tools for the person's agent (`session_fetch`, `session_check`, `session_submit`, through `ff session mcp`): fetch the workspace, run checks, submit. Authenticated as the person |
| Pre-submit checks | `checks_from` names later steps; the session may run their checks on demand, with the same task, tools, model and commit as the later step will use. A check never appears for the first time after submission (the prototype's specification session took 8 rounds without this) |
| Submission | The person submits; the engine imports the committed files at that exact commit as the declared artifacts, validates them, and the decision takes the submitted outcome |
| Trust boundary | Hooks and policy do not apply on the person's machine. The engine validates what is submitted, and the person is the accountable actor |

### 4.5 Breakpoints and merge decisions

A **breakpoint** is set by a person through the API on a step of a running run;
the run pauses before that step and opens a breakpoint decision, each time it is
about to start it, until the person clears it (LOG 206). A **merge
decision** is how `scm.merge` asks a person when the engine may not merge
without asking (`engine_can_merge: false`, or F1 at merge time) or the code
host refused its merge. It is a
`<level>.merge_action` decision like any other, so approval rules on it
(`docs/05` section 3.2) take effect (LOG 331; LOG 123 superseded):

| Element | Detail |
|---|---|
| Form | A gate on the running `scm.merge` step, not a step of its own. Choices `approve` and `reject`. It never auto-resolves: the step has no `auto` outcome |
| Opening | The first read that finds the pull request open, in an execution that has raised none, returns to the run, which opens the decision and starts the same execution again at once: no attempt is used. It names the commit it asks about. One decision is open at a time; a second follows in the same execution only when an approval did not merge. It opens whether or not an approval rule names `*.merge_action`; with none, the default rule applies (LOG 351) |
| While it is open | The step reads the pull request every poll interval; a pull request event wakes it to read at once (events wake, reads confirm, `docs/02` section 2.3). The engine does not try to merge |
| `approve` | The step is restarted at the same execution and the engine merges the commit the decision named, into the default branch too; the merge record names the approver. If the work branch has moved since, nothing is merged and the decision opens again for the new commit, saying so. If the parent has moved, the outcome is `base_moved`, and the merge after the catch-up is a new decision. If the pull request was closed meanwhile, `declined`. Whatever the cancelled watch's last read returns is discarded: the restarted watch reads again (LOG 492) |
| Refused by the code host | The decision opens again, or for the first time where the engine did not have to ask, with the code host's reason. The engine tries again only when a person approves again; merging the pull request on the code host ends the step as below |
| Evidence is missing | Where a person decides, a commit with no passing `test.run` or `ci.checks` result the step requires (section 7.3) still opens the decision. It lists each missing result, with the results the run does hold, and its choices are `check_again`, `merge_anyway` and `reject`. `merge_anyway` needs, beside a role the approval rule names, the override of that name (`admin` by default, `docs/05` section 5) and a reason, and is not given from chat. The engine then merges that commit as `approve` does, and the merge record names what was missing. No evidence is added (F7, evidence comes only from engine actions). `check_again` ends the step `checks_failed`. If the branch moves after the question, the new commit is not merged: with no evidence of its own, the step ends `checks_failed` |
| `reject` | The step ends `declined`, as closing the pull request does, and its watch is cancelled (LOG 349) |
| Merged on the code host first | Accepted and the run continues: the step returns `merged`, the decision closes as answered on the code host, and the timeline records the code host login of whoever merged and that the decision was not given through Feature Flow. No intervention is raised. Branch protection on the code host governs merges made there; the approval rules govern merges requested through Feature Flow (LOG 341, the product owner's decision of 2026-11-21) |
| Closed on the code host first | The step ends `declined`, and the decision closes the same way |
| The step stops | A work failure or an intervention closes the decision without an answer |

---

## 5. Composition

### 5.1 `run.child`

| Element | Detail |
|---|---|
| Form | Child workflow |
| Inputs | `template` (a library reference to a template), `repositories` (a list), `parameters` (a map), `tracker_issue` (the child's own; it never inherits its parent's, LOG 185). Any other key is refused at load (check 31; LOG 346): `run_gate` was dropped (LOG 264), and a child's level is its template's (LOG 358). Evaluated values are checked at step start, before the child is created (LOG 488) |
| Outcomes | From the child's status (`docs/03` section 9.3) |
| Idempotency | By run id and step key: a retry adopts the existing child |
| Checks | The root's work-item budget before creating the child (F11; counted in the record store, LOG 187), with what an administrator added to it (`raise_work_items`, `docs/05` section 5). Before that, that its repositories are this run's (check 40, `docs/03` section 9.1) |
| Artifacts | Out: a reference to the child run. The child's artifacts are consumable with `from: { child: <id> }` |

`parallel` and `for_each` are interpreter constructs, not actions (`docs/03`
section 8).

---

## 6. Planning

### 6.1 Planning authority

An agent step with `planning` (`docs/03` section 2.2) is offered two engine
tools besides `report` and `ask_human` (LOG 519):

| Tool | Input | Answer |
|---|---|---|
| `inspect_plan` | `target`: `self` (default) or `parent` | The plan as the agent may see it: run id, level, revision; its own step and execution; its authority (`targets`; `approval`, why a person approves every change to that plan, absent when none must; `planning.allowed_roles`); the readable form; each step's id, form, role or action, outcomes and routes, protection, status, and the step as written; where the run is; its staged proposal. Not other runs, people, wait or artifact contents, or configuration. Or `unavailable`, with why |
| `propose_patch` | `target`, `base_revision`, `resume_at` (required for `self`), `reason`, `changes` (the operations of `docs/03` section 10.2, as JSON); or `withdraw: true` | `staged`, with `effect: applies` or `needs_approval` and the reasons; `refused`, with the checks' messages; `withdrawn`; `limit`; `unavailable` |

**How a proposal takes effect.** `propose_patch` checks the patch against the
live plan without changing it (a workflow query, so nothing enters the run's
history) and stages it in the record store, in the data of a `patch_staged`
agent event. The endpoint itself refuses a patch that does not read, or one for
`self` without `resume_at`; every other check is the core's, the same function
the report's patch goes through. A later proposal that passes replaces the
staged one; one that is refused leaves it, and the answer says so. At most 5
proposals an attempt, staged or refused, of at most 64 KB each. The tool returns at
once: nothing changes while the step runs. The staged patch travels with the
step's next accepted `report`, and the core decides it as any patch
(`docs/03` section 10.3), by the rules of `docs/05` section 6:

| At the report | Then |
|---|---|
| Applied | The plan moves to its next revision and the run continues at `resume_at`, instead of the outcome's route. `resume_at` may name the proposer, which runs again within its attempts |
| Held for a person | A `patch_approval` wait opens at the step. Its prompt, written by the core as plain text, gives the agent's reason, why it needs approval, where the run continues, and the changes as YAML. Approved: applied, then `resume_at`. Rejected: the outcome's route |
| Refused, because the plan moved since it was staged | The endpoint checks it again at `report`, so the agent gets a correction turn naming the checks (section 3.3) |

The agent is told this in a paragraph of its run context (section 3.5), only
when its step has `planning`. With `target: parent`, a child run's step
proposes to the run that started it (`docs/03` section 9.4); `inspect_plan`
then shows the parent's plan as the parent shows it to a child, with the step's
own authority.

An agent cannot propose a library override: no tool sends one. The core's path
for it (LOG 213) is reached only by the `scripted` and `recording` test
runtimes, which also send patches, so workflow tests exercise the patch path
without a model. `planning` also makes the step a target for a person's
`replan` recovery (`docs/01` section 7.2), which is why std's planner and
designer steps have it (LOG 509).

### 6.2 `plan.expand`

| Element | Detail |
|---|---|
| Form | An activity reads the list artifact; the core builds the patch from at most 500 items and applies it through the patch path |
| Inputs | `from` (a list artifact), `shape` (`parallel` or `chain`), `target` (the `parallel` to fill, or the step to chain after), `on_other` (for a chain), `step` (the step to create per item, with `$.<field>` paths into the item). Its own inputs are evaluated and checked against its schema at step start, like any action's, and the list is read and the patch built with those values, not evaluated again (check 31; LOG 488). The created step's inputs are checked against its action's schema at load, `$.` paths when the patch is validated (check 31) |
| Outcomes | `expanded` |
| Effect | A patch, applied like any other and recorded with `proposed_by: engine`. The engine's patch only adds and removes branches and chains steps (`add_branch`, `remove_branch`, `chain`, `insert`) |
| Expanding again | Into a `parallel` an earlier expansion filled, only what changed (`docs/03` section 10.4; LOG 506). A first expansion gives the same patch as before |

---

## 7. Source control

The engine creates a run's work branch in a repository the first time a step
touches that repository, from the run's parent branch, and records the
baseline commit. When two steps do so at once, one creates it and the other uses
it. A run that integrates into the default branch fetches its
start point first, so it never starts from a stale clone (from FF). A run that
restarts an ended one goes on with that run's work branch and pull requests
(`docs/05` section 5), so where a branch or comment key below holds a run id, it
is the first run's.

### 7.1 `scm.catch_up`

Merges the parent branch into the work branch, so the work is tested against
what it will merge into.

| Element | Detail |
|---|---|
| Inputs | `repository` (default: the step's) |
| Outcomes | `updated`, with output `changed` (true if the work branch did not already contain the parent); `conflict` |
| Notes | A no-op merge is `updated` with `changed: false` (the GitHub 204 case, Spike 3). The standard fragment routes `changed: true` to a re-test and `conflict` to an agent that resolves it, then back through tests and review |

### 7.2 `scm.pull_request`

Opens the work branch's pull request into its parent branch, or updates it.

| Element | Detail |
|---|---|
| Inputs | `title`, `body` (a prompt reference, rendered), `draft`, `post_declines` (default `true`), `post_review` (default `true`). With no `title`, the run's tracker issue gives it: `"<issue title> (<key>)"`, a GitHub key `owner/repo#200` shortened to `#200`, a Jira key as it is; with no issue, or one that does not read (a timeline event says so), `"<level>: <run>"` from the run's record (LOG 531) |
| Outcomes | `ready`. Output: the pull request reference |
| Idempotency | Marker in the body; a retry adopts the existing pull request |
| Behaviour | Posts the declines the run's ledger already holds for the repository, under each declining triage's own comment key, so none is posted twice (LOG 249). Then, unless `post_review: false`, posts the **review summary** as one comment: the heading "Feature Flow review"; a table of each reviewer's current `findings_report` in this run (one per reviewer step, produced by an agent step) with its angle, findings and blocking findings; under each angle its verdict and what it checked (the report's `summary`, `docs/08` section 6.2), or "No verdict recorded."; the run's ledger tally (open with blocking, fixed, declined, escalated); and a line naming the run's review report in the console. Every reviewer string is a code span, fenced longer than any backtick run in it, so it is shown as written and never read as Markdown or a mention. The comment key is `review/<run id>/<first 16 hex digits of the SHA-256 of the sorted report references>`: a retry or re-entry with the same reports posts nothing twice, and a later review pass (re-verify, then deliver again) posts a new comment, the earlier ones staying. With no reviewer's report in scope nothing is posted, and a timeline event says so (LOG 574) |
| Record | Once open, the pull request is read and written as a pull request record under the step. Every engine read of a run's pull request does the same (`ci.checks` with the checks it read, `scm.merge` and its polls while its decision is open, a further read after the engine merges, `wait.condition`): a record is written only when the state, files, checks or the reading step changed, so a polling step writes nothing while the pull request stands still; a read without checks keeps the recorded checks of the same head; files are listed again only when the head or base moved, and a failed listing never fails the step (LOG 531) |

### 7.3 `scm.merge`

Merges the work branch into its parent branch.

| Element | Detail |
|---|---|
| Inputs | `engine_can_merge` (default `true`: merge without asking a person), `squash` (default `false`), `require_checks` (default `true`: a passing `ci.checks` result for the exact head being merged must exist), `require_tested` (default `true`: a passing `test.run` result for the exact head being merged must exist). The organisation may lock `require_checks` and `require_tested` on (`docs/05` section 3.1) |
| Outcomes | `merged`; `base_moved` (the parent moved since catch-up); `checks_failed` (required evidence is missing, and the engine would have merged without asking or a person chose `check_again`); `declined` (the `<level>.merge_action` decision was rejected, or the pull request was closed without merging; section 4.5) |
| Idempotency | If the parent already contains the merge, or a person's merge is on the code host, the merge happened: `merged` |
| Limits | Attempts 3 by default, used by executions that end other than `base_moved`. A `base_moved` loop through catch-up re-enters this step and counts against the installation's `defaults.limits.races` instead (default 10, held to the organisation's per-step attempts ceiling where that is lower), checked on every execution like any allowance (F4), so a work branch that keeps losing races is still bounded, then escalates. A refusal means a sibling merged, so the loop cannot spin without progress (SP4; LOG 61). |

When the engine merges: it builds the merge commit (or squash commit) from
exactly the head the evidence was recorded for, and pushes it to the parent,
refusing if the parent has moved since that head was caught up. The tested head
is whatever the run's own `test.run` and `ci.checks` evidence names; the
standard fragment re-tests after a catch-up that changed the branch (`docs/08`
section 6.3). With `require_tested` and `require_checks` on, nothing without
evidence can land unless an administrator merges it anyway, on the record
(section 4.5). A merge the engine may make without asking never does: it ends
`checks_failed`.
There is no merge lock: work merges the way a team of developers does.
After a squash, the engine closes the pull request with a
link to the squash commit, because the code host does not show it as merged.

When the engine may not merge without asking (`engine_can_merge: false`, or F1),
or the code host refuses its merge, the step opens its `<level>.merge_action`
decision (section 4.5). Approving it makes the engine merge, as above, the
commit the decision named. A person's merge on the code host is `merged` too,
and a rejection is `declined`.

Whether the engine may merge into the **default branch** without asking is a safety floor
(`docs/05`). The step re-checks it at merge time, reading the default branch
from the code host. The step records who merged, who approved it, what evidence was missing if it was merged anyway, the method, and the head it
replaced, so later evidence on the squashed branch still counts (from FF).

### 7.4 `scm.revert`

Input `pull_request` (default: the run's pull request in the step's
repository). Opens a revert pull request for it. Outcome `opened`.
Merging the revert is a separate `scm.merge`. Its evidence, `revert_record`, names both pull
requests, so `delivery.report` does not count a reverted merge (LOG 180).

---

## 8. Waiting

### 8.1 `ci.checks`

Waits for every check on the pull request's head commit, including checks that
register late.

| Element | Detail |
|---|---|
| Inputs | `expected` (check names that must appear), `grace` (when CI is configured, how long to wait for checks to appear before judging those seen; default 2 minutes), `poll_every` (at least 5 s), `timeout` (default 2 hours) |
| Outcomes | `passed` (with output `skipped`, the number of skipped checks); `failed` |
| Behaviour | Does not pass while a check the target branch requires (its protection: the pull request's base, else the parent branch) or an `expected` name has not appeared, so an early third-party check does not read as "all passed". When the CI provider says CI is configured, it does not pass within `grace` of starting to wait, so any check that appears in that window is waited for too; it does not predict which workflows will run (LOG 147). A head commit that changes while waiting, or the timeout, raises an intervention |
| Evidence | Check results, which `scm.merge` reads. They hold the end of the log (1,000 lines) of each check that did not pass, read from the CI provider for the agent that repairs it, or why it has none: a third party's check, or a log that is gone, does not change the outcome (LOG 593) |

### 8.2 `wait.condition`

Waits for an external state, from FF's `awaitCondition`.

| Element | Detail |
|---|---|
| Inputs | One condition: `pull_request` (`approved`, `merged` or `mergeable`), `checks: passed` (judged as `ci.checks` judges them, with its default `grace`), or `tracker` (`issue`, default the run's tracker issue; `statuses`, the library statuses that meet it; `unmet`, those that do not); `poll_every`; `timeout` (default 7 days). The condition decides what check 21 asks for: a code host, a code host's check status, or a tracker (LOG 489) |
| Outcomes | `met`; `unmet` (closed unmerged, changes requested, failed checks, an issue in an `unmet` status) |
| Behaviour | Holds no worker slot between reads: the activity reads, then is retried after `poll_every`; an inbound event wakes it to read at once (`docs/02` section 2.3). The timeout raises an intervention |

---

## 9. Testing and analysis

### 9.1 `test.run`

Runs a repository's declared test tiers.

| Element | Detail |
|---|---|
| Inputs | `tier_tags` (select tiers by tag; the tiers themselves are repository facts), `baseline` (true: this run records the baseline) |
| Outcomes | `passed`, `failed`, `baseline_failed` |
| Behaviour | Tiers run where the manifest says: in a sandbox, or delegated to CI through the CI provider inside the same step (a tier that needs Docker or Windows must target CI). Results are parsed from the declared format (TRX, JUnit) into **test results evidence** |
| Baseline | The first `test.run` with `baseline: true` records the baseline. A baseline that is not clean returns `baseline_failed`, because later failures could not be attributed; the standard `baseline` fragment escalates it (from FF) |
| Carried result | If the head was already tested with the same tiers (for example after a catch-up that changed nothing), the earlier result is adopted and nothing runs (from FF) |
| Cannot answer | No manifest, a tag with no tier, a checkout not at the expected commit, unparseable results: an intervention |

### 9.2 `test.integration`

`test.run` across repositories: the tiers tagged `tier_tags` (default
`integration`) in each of `repositories` (default the run's), as one test
results evidence. It starts no services; a tier that needs them runs in CI
(LOG 120). Outcomes `passed`, `failed`.

### 9.3 `analysis.run`

Runs the static analyser the manifest declares (`static_analysis`: `analyser`
of `sarif`, `sonarcloud` or `none`; for `sarif`, the `command` and
`sarif_path`), or, planned (`docs/12` R3), reads SonarCloud's from CI, and compares with the baseline.
Inputs: `baseline`; `fail_on` (`new_issues`, the default, `any_issues`, or
`never`); `min_level` (the lowest severity that counts, default `warning`).
Outcomes `passed`, `failed`.
Produces **analysis results evidence**. No analyser declared: `passed`, with
nothing to do (section 1).

---

## 10. Evidence and validation

### 10.1 Evidence types

Artifact types marked `evidence: true` may be produced only by engine actions
(`docs/01` section 5.2). The standard evidence types: test results, analysis
results, check results, merge records, validation reports, trace reports.
Load check 12 refuses an agent step, a decision or a session that produces
one, and an `artifact.import` that declares one for what it imports or names
one as a file's `type`: an imported file is not evidence the engine made (L9).
A file's `type` set by an expression is known only when the step runs: there,
`artifact.import` resolves it against the run's library lock and cannot answer
if it is an evidence type (LOG 353).

### 10.2 Validators

A **validator** is a named, deterministic check over one or more artifacts. It
returns findings with codes and severities, and may offer a report artifact.
Validators are the plug point for any rule a workflow wants checked without an
agent's judgement.

| Kind | Where defined |
|---|---|
| Schema and structure | Library artifact types: JSON Schema for data; required headings and identifiers for Markdown (from FF) |
| Cross-artifact | Validator providers (`docs/06`): code shipped with the engine or by an organisation, selected by name |

The standard set, from FF's validators:

| Validator | Checks |
|---|---|
| `requirement_support` | Every item's `supports` links resolve; every item supports something or gives a reason; every requirement above has a supporter |
| `requirement_ownership` | Every item in a parent-written plan names an owner |
| `requirement_inheritance` | A child's plan holds every item it owns, with its id and every link the parent gave it, compared by the document each names (it may add links, LOG 191, 200), and none owned by another |
| `verification_method_support` | Every acceptance criterion without an owner has a verification method |
| `verification_satisfaction` | The agent's evidence claims match passing tests in the engine's test results evidence |
| `requirement_trace` | Every requirement of this run traces through owners and supporting items, across completed children, to passing tests at commits the work contains |
| `tests_added` | A fix's claims name at least one test that is new or changed since the commit the finding was raised on |
| `document_rules` | The rules std's types state that a schema cannot, one document at a time: unique ids, a work list's dependencies known and acyclic and its repositories the run's (`docs/03` section 9.1), a finding triaged once, a findings report's `same_as` naming a finding of the run's ledger at the same repository and file (the request carries the ledger, LOG 511). std's types name it, so it runs when the document is produced (LOG 247) |

### 10.3 `artifact.validate`

| Element | Detail |
|---|---|
| Inputs | `validation`: a list of validators, each with `subjects` (consumed artifacts) and `options` |
| Outcomes | `valid`; `invalid` |
| Evidence | A validation report, and any report a validator offers (a trace report) |
| Behaviour | Freezes every repository the run has prepared at its work branch head, so a validator can compare evidence against those commits. A missing validator or unreadable subject raises an intervention. A subject marked `optional` that does not exist is passed to the validator as absent, so `requirement_inheritance` passes for a ticket with no parent plan (LOG 63) |

---

## 11. Findings

The ledger is an engine mechanism; what to do about findings is the
workflow's (`docs/01` section 6, RW4).

### 11.1 `findings.record`

| Element | Detail |
|---|---|
| Inputs | `source`: an artifact of type findings report (from a reviewer agent step), or a findings source provider by name (`copilot_review`, the Copilot review on the pull request). `reopen_on`: when a re-raise of a `fixed` or `declined` finding reopens it: `code_change`, `always` or `never`. The engine default, `code_change`, is a fallback; the standard library sets it explicitly |
| Outcomes | `recorded`, with outputs `new`, `reraised`, `reopened`, `repeat_fixes` (findings reopened after being fixed at least twice); `unavailable` (the external source could not review, for example Copilot review not enabled, or it stayed pending for 30 minutes) |
| Behaviour | Matches each finding against the ledger (including children's) and records it as new or as a re-raise. A finding that names a ledger id in `same_as` is that finding; one that does not is matched by its fingerprint. A finding that repeats one already in the ledger, any pass, any angle, is the same finding: a declined one stays declined unless the code it concerns changed (LOG 511). Findings of one report that resolve to the same ledger finding are recorded once. A re-raise records whether the code at the finding changed since the finding last changed state: whether the finding's file, where the ledger has it, differs between that revision and the work branch head (LOG 162). A re-raise never weakens the finding: blocking, demonstrated and the higher severity are kept (LOG 169); a `same_as` re-raise keeps the finding's location and title. Applies `reopen_on`. A report that does not read as a findings report, or a `same_as` naming no ledger finding or one at another repository or file, raises an intervention; `std`'s findings report type refuses such a `same_as` when the reviewer produces the report, so the reviewer corrects it in its session (`document_rules`) |

### 11.2 `findings.triage`

| Element | Detail |
|---|---|
| Inputs | `from`: a triage artifact (from a triage agent step, or a person's answer to a decision, LOG 248) listing, per finding, the new state (`fixed`, `declined`, `escalated`, `open`) and a reason; `states`: the states this step's producer may change a finding from and to (none given: all four; a non-empty list of them, LOG 168, 512); `post_declines` (default `true`: post each decline reason on the pull request); `complete` (default `false`: with `true`, the triage must decide every finding of the run in the classes `person_decides` names, except those whose current state a person set, else it is `invalid`; for a person's triage, LOG 248, 512); `person_decides`: the classes a person decides, a non-empty list of `escalated`, `declined_blocking` (declined though blocking) and `declined_demonstrated` (declined though demonstrated), written as a literal, so an expression, null or an empty list is refused at load (check 31); unset, all three. It is workflow policy: the API reads it from the run's plan to say which findings need a person (the union over the plan's steps with `complete: true`, or all three when none sets it), through the same reader as the engine, so the two cannot disagree; `complete` is a literal for the same reason |
| Outcomes | `applied`, with outputs `escalated`, `declined_blocking` and `declined_demonstrated` (this triage's escalations, its declines of blocking findings and its declines of demonstrated findings, counted by the engine over its decisions only; a blocking demonstrated decline counts in both); `invalid` (nothing applied) |
| Behaviour | Applies each state change with its actor and reason. An entry that restates a finding's current state changes nothing and is accepted: an agent's records nothing and counts nothing; a person's is recorded as their decision (LOG 512). A triage entry naming an unknown finding, a change from or to a state outside `states`, a move to `fixed` with nothing committed to the finding's repository since it was raised or reopened, or a triage that does not read, is `invalid`; the standard library routes it back to the triage's producer. A decline is posted only where a pull request is open for the finding's repository (LOG 164); `scm.pull_request` posts earlier ones when it opens (LOG 249). A triage from a person's answer is recorded as the authenticated person who gave it, any other as its producing step (F8, LOG 248). A person set a finding's current state when the triage event that last changed it, or a later one restating it, names an actor of the run's answers |

The standard library's fragments build review, triage, fix and verification
from an agent reviewer, these two actions and route guards such as
`findings.open_blocking == 0` (`docs/08`). Each action returns the `findings`
namespace (`docs/03` section 5.3) as it left the ledger, with the ledger's
version, and its routes read the new counts; counts of an older version than the
run holds are ignored (LOG 169).

---

## 12. Repository, artifacts, tracker, delivery

| Action | Inputs | Behaviour |
|---|---|---|
| `repo.inspect` | `repository` | Reads the manifest and publishes facts as outputs: `tiers` and `tags` (lists), `ci` (a tier targets CI), `analyser` (its name, or `none`), `integration_environment` (whether the manifest declares one), `manifest_hash`. A reference to any other output is refused at load (check 5; LOG 490), as for `tracker.update` and `delivery.report` |
| `artifact.import` | `repository`, `folder`, `files` (each `{ path, name, type }`), `commit` (a full commit id) | Registers files as artifacts at that commit, validated against their types like an agent's artifacts (LOG 246); an evidence type is refused (section 10.1) |
| `artifact.publish` | `repository`, `folder`, `files` (each `{ artifact, path }`), `title`, `body` | Commits artifacts to a branch of the step's own (`ff/publish/<run>/<step>`) and opens a pull request into the default branch, publishing `pull_request` and `commit`. Section 12.1 says what running it again does |
| `tracker.update` | `op` (`create`, `update`, `transition`, `link`, `comment`), its fields (LOG 183) | One tracker operation, publishing `issue`. Field mapping is provider configuration. Agents have no tracker write identity; this action and declarative `tracker` on steps are the only write paths |
| `delivery.report` | `repositories` | Reads the merge records and states, per repository, whether a merge actually happened: the merge is of the work branch's current head, the parent branch still contains it, and no revert the run opened of it is merged or open (LOG 180). Publishes `merged` and `not_merged`. `complete` only if every one merged, so a run redirected past a merge cannot report success (from FF) |

### 12.1 Running `artifact.publish` again

A step that runs again, as in a loop back from a review, replaces its branch
with one new commit on the default branch as it is now. A run that restarts an ended
one does the same with the ended run's branch and pull request. It compares no file
contents: the pull request shows what would change, and any conflict.

| When it runs again | What it does |
|---|---|
| Its pull request is open | Updates that pull request |
| Its pull request was merged or closed | Opens another. A closed one is not reopened |
| The default branch already holds the files | `published`, with empty `pull_request` and `commit`. The branch, and a pull request still open from it, are left as they were |
| The branch holds a commit the step did not make, or moves while it writes | `conflict` (blocked), and the branch is left alone, so nobody's edit is overwritten. The step's summary and its record say why. Keep the edit elsewhere and delete the branch, and the step can run again |
| The code host refuses the push or the pull request | The step fails, or asks a person, with the code host's reason, as any action does |

### 12.2 Examples of the actions no standard workflow uses

The standard library uses the other actions, and is their example. These five
are for a team's own workflows.

`wait.condition`: hold the run until the ticket reaches a status, such as one a
deployment sets.

```yaml
- id: wait_for_release
  action: wait.condition
  with:
    tracker: { statuses: [done], unmet: [cancelled] }
    timeout: 14d
  routes: { met: announce, unmet: { end: rejected } }
```

`repo.inspect`: skip the wait for CI in a repository that has none.

```yaml
- id: inspect
  action: repo.inspect
  routes:
    inspected:
      - when: "steps.inspect.outputs.ci"
        to: checks
      - to: merge
```

`artifact.import`: start from a plan already in a repository, at an exact commit.

```yaml
- id: import_plan
  action: artifact.import
  with:
    folder: plans
    commit: { expr: "params.plan_commit" }
    files: [{ path: requirements.yaml, name: requirements, type: std:artifact_types/requirements }]
  produces: { imported: [{ name: requirements, type: std:artifact_types/requirements }] }
  routes: { imported: publish_plan }
```

`artifact.publish`: put the plan in a documentation repository for people to
read. On `conflict` a person is asked.

```yaml
- id: publish_plan
  action: artifact.publish
  with:
    repository: acme/docs
    folder: plans
    files: [{ artifact: requirements, path: requirements.yaml }]
    title: The plan for review
  consumes: [{ name: requirements }]
  routes: { published: comment, conflict: { escalate: true } }
```

`tracker.update`: tell the ticket where the plan is.

```yaml
- id: comment
  action: tracker.update
  with:
    op: comment
    issue: { expr: "run.tracker_issue" }
    body: { expr: "'The plan is in ' + steps.publish_plan.outputs.pull_request" }
  routes: { done: { end: completed }, not_found: { escalate: true } }
```

---

## 13. Open questions

| # | Question | Recommendation |
|---|---|---|
| 1 | Should `ci.checks` keep FF's reading of `.github/workflows` to tell "no CI" from "not started"? It is GitHub-specific | Yes, inside the GitHub CI provider, behind a provider method; since LOG 147 it answers only "is CI configured for this head" (`HasCiAsync`), and the target branch's required checks say what must pass. Other providers answer it their own way |

Judgement calls made in this document are in `docs/LOG.md`, under the entries that name `04`.
