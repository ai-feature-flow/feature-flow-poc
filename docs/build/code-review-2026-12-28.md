# Code review, 28 December 2026

A review of the whole codebase against the product owner's intent: as simple and
modular as possible, with agents controlled by default and people able to
override any control on purpose. It asks where the code is over-engineered, hard
to change or wrong.

This is a snapshot of `main` at `67207a0`; its links point at that commit. The
work it led to is tracked in
[GitHub issues](https://github.com/ai-feature-flow/feature-flow-poc/issues),
grouped by [milestone](https://github.com/ai-feature-flow/feature-flow-poc/milestones).
Progress is recorded there, not here.

**How it was done.** Four reviewer agents read the engine actions and agent
worker, the providers, the API and console, and the workflow language. The
coordinating agent read the interpreter core and the Temporal workflow, and
checked the main claims against the code. The first two bugs in section 1 were
reproduced by driving the real interpreter with the standard ticket template;
the others were found by reading the code. Line savings are estimates.

## Verdict

**Keep it, don't rewrite it.** The foundations are good, and the agent security
model matches the intent. There is a lot of unnecessary complexity, though, and
people cannot fully override the controls. The review also found real bugs.

## 1. Bugs

| Bug | Effect |
|---|---|
| Reviewers get out-of-date claims ([`Artifacts.cs`][artifacts]) | The "latest" artifact is chosen by step scope, then alphabetically by step id. After a repair, all five reviewers still get the original implementer's claims. Reproduced |
| CI failures never reach an agent that can fix them ([`merge_into_parent.yaml`][merge]) | If the engine's own tests still pass, all five reviewers run again on unchanged code, and it goes back to CI. Reproduced |
| `depends_on` is ignored ([`work_list.yaml`][worklist]) | Planners are told to state which tickets must merge first, but nothing enforces the order |
| Only the first repository is delivered ([`merge_into_parent.yaml`][merge]) | Ticket and epic runs accept several repositories, and nothing was found that refuses the extras |
| Audit writes can fail silently ([`ApiApp.Overrides.cs`][overrides]) | The result of the write is discarded, so an override can take effect with no record |
| A crashed worker goes unnoticed ([`Composition.cs`][composition]) | The process stays up but does no work |
| A wrongly typed tool argument can end an agent's session ([`AgentEndpoint.cs`][endpoint]) | It is treated as an engine outage: retried, then the session is stopped |

## 2. Where people are still blocked

`docs/00` says a person may override anything within the organisation's limits
(P3). In practice, someone who holds every role still meets these:

| Blocked today | Suggested change |
|---|---|
| Approving a merge to the default branch only asks someone to merge it on the code host, unless the organisation's configuration allows engine merges | Approve means the engine merges, and records who approved |
| Missing test or CI evidence stops a merge without asking anyone | Offer "merge anyway", for administrators |
| A run won't start if the default branch is unprotected, with no way round it | Warn, and let a person accept |
| Nothing can be run again or restarted once a run ends; the console's two buttons for it are always disabled | Build restart from a step |
| Going past a protected step means skipping it first, and a running step cannot be skipped | One confirmed action that does both |
| Administrators cannot answer approvals unless they also hold `approver` | Administrator includes approver |
| Nobody can grant a permission while a run is going | Add an audited "grant this permission to this person for this run" |

The pattern to copy already exists: an administrator can exceed the attempt
limit by giving a reason, and it is recorded.

## 3. Over-engineering

The possible deletions add up to roughly 4,000 of about 54,000 lines, or 7%. The
larger cost is the number of concepts, not the amount of code.

- **Standard ticket workflow.** A clean ticket runs 24 steps and 7 agent calls,
  5 of them reviewers. One fix pass adds about 8 more calls. The review angles
  cannot be changed without copying a fragment.
- **Workflow language.** Some features do nothing (`verdicts`, `ratifies`,
  `from_artifact`). Others are used by no shipped workflow, including
  `join: any`, chained expansion and five actions.
- **Agent plan changes.** A large set of rules works out whether an agent's patch
  touches protected steps, widens its authority or skips something. "Every agent
  patch needs approval unless the workflow opts out" would replace much of it.
- **Unlikely cases.** Creating a ticket can probe dozens of issue numbers to
  avoid a rare duplicate. The live feed has a replay buffer, although the console
  reads everything again when it reconnects. Production merge code contains a
  force-push switch that only a test uses.
- **Unused provider features.** Four interface methods have no production caller,
  and every shipped provider sets every capability flag to true.
- **Hand-built parts.** A Markdown parser, and two nearly identical SQL layers for
  SQLite and Postgres.

## 4. Architecture and code quality

- **Very large classes are split across files,** which divides the text but not
  the responsibilities: `RunCore` (about 4,400 lines in 14 files), the API's
  handlers (about 3,750 in 21 files) and the agent step runner (about 900 lines).
- **State is recovered by parsing log text.** The API and the agent worker's
  recovery read values back out of event messages, so rewording a message can
  break them.
- **Rules are duplicated.** The console repeats the core's steering checks and has
  already drifted from them.
- **The abstractions package holds vendor code,** including the Claude Code and
  Copilot CLI transcript readers.
- **Reading costs will grow.** Listing runs loads every run, plus a query for
  each. SQLite lacks several indexes that Postgres has.
- **It is hard to read.** The C# in `src/` has 847 lines over 160 characters, 453
  that cite a decision-log number and 684 that cite a design document. A comment
  should give the reason itself.
- **The repository carries its history.** `spikes/` has 1,369 tracked files, more
  than source and tests combined, and `docs/LOG.md` has 558 entries.

## 5. What to keep

- **Agent isolation.** The sandbox holds no push or model credential, private
  networks are blocked, and tokens are limited to one step. No escape was found.
  Docker sandboxes do need memory, CPU and process limits.
- **Durable execution.** The pure core and Temporal shell, with their retries and
  crash recovery. This complexity is justified.
- **Merge safety.** The engine only lands exactly what was tested.
- **Extension points.** A new action or provider takes very few edits.
- **Tests.** Coverage is broad, and workflow tests do not need Temporal.

## 6. Order of work

| Milestone | Why there |
|---|---|
| 1. Bugs and safety | The defects affect every run |
| 2. Human override | The largest gap between the code and the intent |
| 3. Lighter ticket workflow | Cheap, and cuts the cost of every ticket |
| 4. Remove what isn't needed | Before restructuring, so that code about to be deleted is not reorganised first |
| 5. Restructure | Easier once the unused parts are gone |
| 6. Readability and tidy-up | Can be done alongside the others |

## 7. Judgement calls

Not yet reviewed by the product owner:

- What counts as over-engineered, in section 3, and the suggested changes in
  section 2, apart from those settled in section 8.
- The order of work in section 6, and the priorities given to the issues.
- Which unused features to delete (`docs/LOG.md`, entry 590). Few: today's
  workflows are a first guess, so being unused by them is not a reason to go.
- That a plan a person wrote or agreed in an interactive session needs approval
  to change whatever the level's setting (entry 591).

## 8. Open questions

None open. The product owner answered them all on 2026-12-28 (`docs/LOG.md`,
entries 586 to 589, 591 and 592):

| # | Question | Answer |
|---|---|---|
| 1 | Should Approve make the engine merge, even into the default branch? | Yes. Branch protection on the code host prevents it where that is needed |
| 2 | Should any rule be impossible for an administrator to override? | Only three: agents never hold credentials, the audit record cannot be faked, and secrets are never stored in configuration |
| 3 | Does anyone outside this repository use its workflow language? | No. Delete unused features, but use judgement: the workflows will change, and a feature they do not use yet may still be wanted |
| 4 | Is corporate use by several teams needed soon? | No. A trial by a single team is likely soon, and more development is expected then. Until then the team and multiple-approver features are frozen: faults are fixed, nothing is added |
| 5 | When does an agent's plan change need approval? | It is set per level. The top-level plan, made interactively, does not change without approval. Below it, agents may plan, carry out and revise an epic with nobody present, once people trust them to. Until then a person approves every change |
| 6 | May a small library replace the hand-written Markdown parser? | Yes |

The fifth answer replaces the suggestion in section 3 that every agent patch
needs approval unless the workflow opts out.

[artifacts]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/src/FeatureFlow.Interpreter/Artifacts.cs#L88
[merge]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/library/std/fragments/merge_into_parent.yaml#L58-L65
[worklist]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/library/std/artifact_types/work_list.yaml#L39
[overrides]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/src/FeatureFlow.Api/ApiApp.Overrides.cs#L78
[composition]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/src/FeatureFlow.Hosting/Composition.cs#L247-L266
[endpoint]: https://github.com/ai-feature-flow/feature-flow-poc/blob/67207a0394c5d5f7339a4c9a97d8df5d75124b34/src/FeatureFlow.Engine.Agent/AgentEndpoint.cs#L311-L315
