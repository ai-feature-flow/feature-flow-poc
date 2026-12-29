# Guardrails and policy

Status: draft, 2026-10-31.

This document owns every rule the engine enforces regardless of the workflow
(the safety floors), which of them a person may override, the organisation's
policy model, and what a human may change in a running run. Principles P1 to P3
and P8 (`docs/00-principles.md`) are the basis. The settings themselves are
listed in `docs/07`; this document gives their meaning.

---

## 1. Safety floors

A safety floor passes the guardrail test (P2): it is needed for safety or for a
trustworthy record, whatever the workflow says. **Every floor binds agents and
workflows: no template, patch or agent relaxes one.** Only organisation
configuration may set the values a floor allows, and some floors have no
setting at all.

People are different (P3). Three rules are absolute, for an administrator too.
Every other floor is a default that a person with the right role may override,
on the record.

### 1.1 The three absolute rules

1. **Agents never hold credentials.**
2. **The audit record cannot be faked.**
3. **Secrets are never stored in configuration.**

These floors carry them out:

| # | Floor | Rule | Setting |
|---|---|---|---|
| F5 | **No push credential for agents.** Agents hold no code host credential: the checkout arrives as a bundle with no remote (LOG 95). Only the engine pushes and merges. The engine's own identity cannot change branch protection | 1 | None |
| F6 | **Model credentials stay out of the sandbox.** A model proxy adds the key; the agent never holds it (`docs/07` section 2, `model_access`) | 1 | Installation configures the proxy |
| F7 | **Evidence integrity.** Evidence artifact types are produced only by engine actions (`docs/01` section 5.2), and not by `artifact.import`, which brings in files the engine did not make (`docs/04` section 10.1) | 2 | None |
| F8 | **Record integrity.** Every decision and override records the actor from authentication, never from the request. An answer that requires a person cannot be given by policy, automation or an agent | 2 | None |
| F9 | **Run status integrity.** A run reports `completed` only by reaching `{ end: completed }`. A run that stops without reaching any `end` route is `incomplete` | 2 | None |
| F2 | **Secrets by reference.** No configuration, template or input may hold a secret value, only a reference to the secrets provider | 3 | None |

They do not stop a person's work. A person who wants to merge without evidence
uses `merge_anyway`, and the record says what was missing; no evidence is added.
A person may end or abort a run at any point, and its status says so.

### 1.2 Defaults a person may override

| # | Floor | Setting | Who may override it, and how (section 5) |
|---|---|---|---|
| F1 | **Default-branch merges.** The engine merges into a repository's default branch only when a person approves that merge, or without asking where the organisation allows it. Default: always ask (section 2) | Organisation, per repository pattern | Whoever the approval rule for `*.merge_action` names (`approver` by default), by approving the merge. `admin`, with `merge_anyway`, where the evidence it requires is missing |
| F3 | **Protected content.** An agent cannot change, remove or bypass a protected step, or make it unreachable; such a change becomes a decision for a person (section 6) | None | `admin`: `skip_protected`, `amend_protected`, `instruct_protected`, `override_library_protected`, `change_role`. Going to a step, re-planning or restarting past a protected step is one action, confirmed by a person who holds `skip` and `skip_protected` |
| F4 | **Attempt ceilings.** Allowances stay within the organisation's ceiling per step and per run, checked on every execution of a step, including when a loop re-enters it | Organisation | `steerer`, up to the hard ceiling: `grant_attempts`. `admin`, beyond it for one run: `grant_attempts_beyond` |
| F10 | **Privilege from role.** A step may tighten its role's write access, never widen it, and may not change its tools. A setting that governs safety is never read from a file an agent can edit | None | `admin`: `change_role` gives the step another role, and with it that role's access and tools. An `amend` that sets wider access or tools on the step itself is refused |
| F11 | **Work-item budget.** A run tree creates no more descendant runs than its budget, within the organisation's ceiling | Organisation | `admin`: `raise_work_items`, for one run tree |

The roles are the defaults; the organisation may change them (`policy.overrides`
and `approval`).

---

## 2. F1 in detail: merges into the default branch

| Rule | Detail |
|---|---|
| Setting | Organisation policy: `merge.default_branch.engine_may_merge`, a list of repository patterns where the engine may merge **without asking**. Default: empty, so a person approves each merge |
| Where it is read | Organisation configuration only. Not from the repository's own file, so no agent commit and no repository maintainer can change it (P8) |
| The workflow's part | A merge step's `engine_can_merge` is the workflow's request to merge without asking. Into the default branch, it may be `true` only where F1 allows |
| Enforcement | At validation (start and every patch), and again by `scm.merge` at merge time, reading the target and the default branch from the code host, never from the plan |
| When the engine may not merge without asking | The step opens a `<level>.merge_action` decision that names the commit. **Approving it makes the engine merge**, into the default branch too: the person has already decided. The engine merges exactly that commit; if the branch has moved since, it merges nothing and asks again. The merge record names who approved (`docs/04` section 4.5) |
| A person merges on the code host before the decision is answered | Accepted; the run continues, the decision closes as answered on the code host, and the timeline records the code host login and that the decision was not given through Feature Flow. Branch protection on the code host governs merges made there; approval rules on `*.merge_action` govern merges requested through Feature Flow (`docs/04` section 4.5; LOG 341) |
| When the code host refuses the engine's merge | For example, because of branch protection. The engine does not try another way, or try again on its own. It opens the decision (again, if the merge was approved) with the code host's reason: a person merges there, approves to have the engine try once more, or rejects |
| Final fallback | Branch protection on the default branch, configured by an identity the engine does not hold. The engine checks it exists at run start and never holds a bypass. Where there is none, the person starting the run is warned and may accept it for that run and its children, and the run's timeline names them. `merge.default_branch.require_protection: true` in the organisation policy refuses such a run instead |

This replaces the first design's seven related settings (review finding 5.5).
The repository-level setting is removed: the organisation grants the engine
merge rights per repository pattern instead.

---

## 3. The policy model

### 3.1 One pattern: the workflow requests, the organisation caps

Most policy follows one pattern (P4). The template states what it wants; the
organisation states the limit; the effective value is the request within the
limit. Validation reports where a request was capped.

| Topic | Workflow requests | Organisation caps |
|---|---|---|
| Auto-resolution of a decision | `auto: <outcome>` on the decision; not on a plan approval | Whether auto-resolution is allowed, per decision type pattern |
| Engine merge into the default branch without asking | `engine_can_merge: true` | F1 |
| Checks before merging | `require_checks` on `scm.merge` | `merge.require_checks`: locked true, a workflow cannot turn checks off. The step may leave `require_checks` unset or set it to a literal `true`; any other value, an expression included, is refused, since run start cannot show that an expression gives `true` (LOG 347) |
| Tests before merging | `require_tested` on `scm.merge` | `merge.require_tested`, applied as `merge.require_checks` is (LOG 342) |
| Attempts | `limits.attempts` | Ceilings per step form and per run (F4) |
| Merge races | Nothing: the allowance is the installation's `defaults.limits.races` | None of its own: the allowance is held to the per-step attempts ceiling (LOG 348) |
| Work items | `budget.max_work_items` on the root template | Ceiling (F11), always locked (LOG 187); an administrator may raise a running tree's limit (`raise_work_items`, section 5) |
| How far agents plan without a person | Nothing: a template cannot ask. Whoever starts the run may ask that a person approves every plan (`approve_plans`) | `planning.levels`, per level (section 6) |
| Agent roles | The roles a template's steps name | `planning.allowed_roles` for steps an agent adds (section 6) |
| Toolsets | The role's toolsets | None: toolsets are not in version 1 (`docs/06` section 3.9) |

A request that exceeds its cap is not silently lowered:

| Cap | Unlocked (`locked: false`) | Locked |
|---|---|---|
| Merge floors (`merge.require_checks`, `merge.require_tested`) | The step's request overrides the default | A step that asks otherwise fails validation with the setting's name |
| An approval rule's `auto: false` | A template's `auto` has no effect: a person answers, and run start warns | The template is refused (check 22; LOG 88) |
| Attempt and work-item ceilings | Always enforced | Always enforced |

Run start checks every step against the per-step caps (`StepCaps`), and a patch
the steps it adds or changes, by the same function (check 22), so a patch cannot
reach an attempt, race or merge-floor value a template could not start with
(F1). A patch's `auto` under a rule that disallows it has no effect. The caps are carried in the run's
state for this (section 8); the step itself does not check them again, since
no step can hold a value the two checks refused (LOG 347).

### 3.2 Who may decide: approval

Approval is the one topic the organisation owns outright: **who may answer a
decision**. It is identity governance, so templates do not carry it.

```yaml
approval:
  - match: "*.merge_action"        # decision type pattern
    roles: [approver]
    min_count: 2
    from_chat: false
    auto: false
  - match: "*"
    roles: [approver]
    min_count: 1
    from_chat: true
    auto: true
```

| Field | Meaning |
|---|---|
| `match` | A decision type pattern. The first matching rule applies |
| `roles` | People roles that may answer |
| `min_count` | How many distinct people must answer the same way: the same choice, whatever words each gives as their reason (`docs/04` section 4.1). Only a person's latest answer counts: changing it withdraws the earlier one |
| `from_chat` | Whether the decision may be answered from a chat client |
| `auto` | Whether auto-resolution is allowed. The template asks; this allows. Not read for a plan approval, a decision that `ratifies`: `planning.levels` alone decides whether it needs a person (section 6) |

Rules are keyed by decision type pattern, not by level name, because levels
are the workflow's (review finding 3.4).

One rule decides whether a person may answer a wait, in the API's
`CheckAnswer`, for every answer route (an answer, a session's submission,
abandonment and checks) and for the `can_answer` a read shows (`GET /runs/{id}`,
`GET /attention`), so a read never offers what the answer would refuse:

| Wait | May answer |
|---|---|
| Gate, agent question, patch approval, breakpoint | The governing rule's `roles` in the run's scope (an administrator holds the other roles, section 3.3) |
| Intervention | The `recover` override's roles; a grant of attempts needs `grant_attempts`'s as well |
| `stalled`, `stuck` | No one: they are the engine's status (409) |

Then, for every kind: an answer through chat needs the rule's `from_chat`; and
where the rule's `min_count` is above 1 beside OIDC, the local token, which has
no groups, is not a person who can be counted (LOG 221). A read's `can_answer`
is also false for a closed wait and for a run no longer `starting` or `running`.

### 3.3 People roles

| Role | May, by default |
|---|---|
| `viewer` | Read runs, artifacts, findings, decisions |
| `approver` | Answer decisions where approval rules name the role |
| `steerer` | The run-time overrides in section 5, except those reserved for `admin` |
| `admin` | Everything `steerer` and `approver` may do, plus changes to protected steps, role changes, library overrides affecting protected steps, and attempt grants beyond the hard ceiling |

So an administrator can answer any decision, and a senior person can always step
in. They count as one person towards a rule's `min_count`, and its `from_chat`
still applies. An organisation that keeps the two apart sets
`policy.admin_includes_approver: false`: an administrator then answers an
approver's decision only when their groups give them `approver` too. A steerer
is never an approver by that role alone.

Roles map to identity-provider groups and may be scoped by team or repository.
These are people's roles, distinct from the library's agent roles (planner,
implementer, reviewer).

### 3.4 Granting a role on one run

When the right person is not in the right group, an administrator gives them a
role on that run, without a configuration change or a restart: Run actions →
Grant a role in the console, `ff run grant <run> <person> <role> --reason <text>`,
or `POST /runs/{id}/grants`. `ff run withdraw` (`withdraw: true`) takes it back.

| Rule | Detail |
|---|---|
| What | `viewer`, `approver` or `steerer`, with what the role implies. Never `admin`, so a grant cannot carry the right to grant |
| Who grants | Only an `admin` of the run by configuration. `policy.overrides` cannot give this to another role, and it is not done from chat. An administrator cannot grant to themselves, which would undo `admin_includes_approver: false` |
| Who receives | A person, by the name their answers are recorded with. An agent cannot hold one: it has no credential for the API, and `policy`, the actor of automatic answers, is refused |
| Where | That run only, not its child runs or its parent |
| When | From the next request, until withdrawn. Withdrawing leaves the roles the person's groups give |
| Effect | The person's roles on the run are those of their groups and those granted, wherever a role is checked. Approval rules, `min_count` and `from_chat` apply unchanged |
| Record | Kept with the run's overrides as `grant_role`: who, the person and role, the reason (required) and when |

---

## 4. Decision types

Every decision has a type (`docs/01` section 7). The library declares the types
its templates use, with a default approval rule; the organisation's `approval`
rules override by pattern (review finding 6.3).

```yaml
# In a library
decision_types:
  - name: ticket.spec_approval
    view: spec
    default_approval: { roles: [approver], min_count: 1, auto: true }
```

| Rule | Detail |
|---|---|
| Unknown type | A decision type no library declares is a validation error at load |
| Precedence | An organisation rule that matches wins over the library's default |
| View | `view` names the console screen a gate of the type is shown on, and with it the title the API gives the wait: `triage` (the findings that need a person, answered with the triage artifact the step produces), `spec` (the consumed requirements and delivery plan, and how each criterion is verified) or `merge` (the pull request, its checks and the evidence). Any library's type may use any of them; another value is refused at load. Without one, the general screen shows the prompt and the outcomes, and asks for the text of any artifact an outcome produces. The view comes from the libraries in the run's lock, so a run locked before its types named one keeps the general screen. A gate with a planning session always shows the session |
| Engine-raised types | The engine raises decisions of type `<level>.escalation`, `<level>.question`, `<level>.patch_approval`, `<level>.breakpoint` and `<level>.merge_action`, with `<level>` the run's level. Every intervention, whatever raised it (an `escalate` route, a step that cannot answer, a timeout), has type `<level>.escalation`. The standard library declares them with patterns (`*.escalation` and so on). `<level>.merge_action` is raised by `scm.merge` when a person must decide the merge (`docs/04` section 4.5). A rule on it governs merges requested through Feature Flow, not a merge a person makes directly on the code host, which branch protection governs (LOG 341) |

---

## 5. Run-time overrides

A person may change a running run in any way the organisation's roles allow
(P3). Every override goes through the API, is authorised by role, and is
recorded with the actor, the change and the person's reason (a comment) when
they give one. A reason is optional, except where it matters (LOG 502): an
answer whose choice routes the step as a failure (a gate's outcome of class
`failure`, such as `rejected`, or `reject` on `merge_action`), `merge_anyway`, ending a run at
an intervention or a breakpoint (`end`), an abort, a library override, `raise_work_items`, and a
`go_to` or `replan` override (which cancel the work in flight, LOG 572) are
refused without one (400), and so are a grant beyond the hard ceiling and an
action that must be confirmed (below), which the run refuses (409) since only it
knows the ceilings and what the action would do. For the privileged ones the
reason is their audit trail. The answer
record keeps it beside the choice (`docs/04` section 4.1); where none is given,
none is recorded or invented.

| Override | Key | Effect | Default role |
|---|---|---|---|
| Answer a decision | `answer` | `docs/04` section 4 | Per approval rules |
| Recovery action at an intervention | `recover` | Retry, go to, re-plan, grant attempts, end (`docs/01` section 7.2) | `steerer` |
| Go to a step | `go_to` | On a running run, outside an intervention: cancel every step in flight and its child run, end every active parallel or chain's branches without deciding its join, withdraw every open wait, and enter the step, with `change.clean_up` (`true` or `false`, default `false`) as a route's. Checked as the recovery go to is: the step is in the plan, and `clean_up` does not aim at a decision. What it cancels, and any protected step it leaves unrun, is confirmed first (below). A step inside a parallel or chain that is running or has not started is refused (go to the container); one inside a decided join runs its branch again. An agent step entered so is told who sent the run there and why. A reason is required. A run that has ended is refused. The result names what was skipped and cancelled (LOG 572) | `steerer` |
| Re-plan | `replan` | As `go_to`, to an agent step with `planning` (LOG 572) | `steerer` |
| Instructions for a step's next attempt | `instruct` | `change.text`, at most 4,096 bytes, added to an agent step's next prompt with who gave it, until the step next succeeds (`docs/04` section 3.5). Replacing the prompt text is not offered: it would let a person drop the reporting instructions (LOG 573) | `steerer`; `admin` for a step in protected content (`instruct_protected`) |
| Set or clear a breakpoint | `breakpoint` | Pause before a step | `steerer` |
| Skip a step | `skip` | Mark it as having ended with a chosen outcome, without running it. The record shows it was skipped. A running step is cancelled first, with its child run, once that is confirmed (below). A parallel or chain running its branches is not skipped: skip the branches, or go to a later step. One not running is skipped whole, once the protected steps inside it are confirmed (below) | `steerer`; `admin` for a step in protected content, and for a parallel or chain with a protected step inside (`skip_protected`) |
| Amend the plan | `amend` | Apply a patch (`docs/03` section 10). Not bound by F3 | `steerer`; `admin` for protected content |
| Change a step's role | `change_role` | Only by a person, never by an agent's patch | `admin` |
| Grant attempts | `grant_attempts` | Up to the hard ceiling (F4); beyond it, for one run, with a reason, its audit trail (LOG 502) | `steerer`; `admin` beyond the hard ceiling (`grant_attempts_beyond`) |
| Override library content | `override_library` | For future steps (`docs/08` section 5.2), with a reason (LOG 502) | `steerer`; `admin` where a protected step resolves the content |
| Merge without evidence | `merge_anyway` | An answer to a merge decision whose commit lacks a test or CI result its step requires (`docs/04` section 4.5), with a reason. It holds even where `merge.require_checks` or `merge.require_tested` is locked: those bind workflows. The decision's approval rule still applies | `admin` |
| Raise the work-item limit | `raise_work_items` | `change.work_items` more descendant runs for one run tree, beyond its budget and the organisation's ceiling (F11), with a reason. Made on the running root run, and refused on a child, since the limit is the tree's. It counts for every run of the tree at once; a step already refused is then tried again with `recover` | `admin` |
| Answer for an agent | `answer_question` | Answer an agent's question | Per approval rules |
| Abort | `abort` | End the run with status `aborted`. Branches and pull requests are left as they are unless the person asks otherwise | `steerer` |
| Restart an ended run | `restart` | Start a new run that goes on from an ended one, at a chosen step or the first (re-run). See below | `steerer` |

**Confirming what an action skips or cancels.** Going to a step, re-planning,
the same two as recovery actions, and a restart may leave protected steps unrun;
so may the skip of a parallel or chain; a go to, a re-plan and the skip of a
running step may cancel work. One rule covers them all:

| Topic | Rule |
|---|---|
| Asking | The run refuses the action (409) and lists what it would do: `confirm`, with `skips`, the protected steps left unrun, and `cancels`, the steps whose work or wait it stops. The run works out both; a client only shows them |
| Confirming | The same request again with those step ids (`change.skips` and `change.cancels` on an override, separated by commas; `skips` on an answer or a restart, which cancel nothing else) and a reason. It is then done at once |
| If the run moved on meanwhile | The run works the lists out again. If either now holds a step that was not confirmed, it refuses with the new lists, so an action never does more than the person confirmed |
| Who may confirm `skips` | Whoever may skip those steps one by one: `skip` and `skip_protected` (403 otherwise) |
| The record | The timeline has `passed_over` for each protected step left unrun and `cancelled` or `wait_closed` for everything stopped. A step passed over is not marked to be skipped: if the run comes back to it, it runs |

**Restarting an ended run.** The ended run stays as it is; `POST
/runs/{id}/restart` starts a new run linked to it. The console offers it as
Restart from a step and Re-run.

| Topic | Rule |
|---|---|
| Which runs | A root run that has ended, whatever its status, and has not been restarted yet: a second restart is made from the new run, and of two requests at once one is refused. A child run is restarted through its root, from the `run.child` step that started it |
| Kept | The plan with its patches, the parameters, the locked library versions and library overrides, the work branch and open pull requests, and every step's executions, outputs, artifacts and findings. The ended run's child runs become the new run's |
| Afresh | Attempts and grants. Breakpoints and skips not yet reached are dropped. The policy in force now applies, and an unprotected default branch is accepted again. A role granted on the ended run (section 3.4) and a raise of its work-item limit (`raise_work_items`) stay with that run. The child runs taken over do count toward the new run's limit, so it may be reached at once; an administrator then raises it again |
| Where it may begin | As a `go_to`: at any step of the plan, with any protected step it leaves unrun confirmed. A parallel or chain that had not finished is entered whole, and its succeeded branches do not run again; a step inside one that was still running is refused. The first step is always allowed |
| How it gets the ended run's state | From the artifact store and the record store, never from Temporal, which may no longer hold the ended run (`docs/02` section 5) |

**Never overridable:** the three absolute rules (section 1.1). An override that
would break one is refused, and the refusal is recorded. An `amend` is held to
the load checks and the organisation's caps whoever makes it: to go beyond a
floor or a cap, a person uses the key made for it (section 1.2).

The API delivers every override but answers, recoveries and `merge_anyway` (which go as answers,
`docs/04` section 4) to the run as one update, which the run's core routes: an
override is idempotent by the id the API gave it, so the same override again
succeeds with its first result and the same id with another key is refused as a
conflict; then the key's arguments, the protected-content variants and the run's
own checks decide whether it applies. The update's validator and handler route
it with the same function, so they refuse the same overrides (LOG 383).

`GET /runs/{id}/actions` says beforehand which overrides on a step the caller
would be refused now, and why. The API answers for the caller's roles and asks
the run for the rest, which answers with those same checks, so no client holds a
copy of them. What has only to be confirmed is not listed as refused.

A patch names the revision it applies to (`base_revision`). Each accepted
revision is recorded as a `plan_revision` artifact (LOG 404), and
`GET /runs/{id}/plan` (`ff run plan <run>`) shows the current one: its number,
its readable form and each step with its status. The CLI sends an argument's
value from a file with `--change <name>=@<file>`, for `amend`'s `patch` and
`override_library`'s `with`; `@@` at the start sends a value that begins with a
literal `@` (LOG 406).

The organisation may change the default role for any override by key, in
`policy.overrides` (`docs/07` section 3). A `_protected` suffix (`skip_protected`,
`amend_protected`, `override_library_protected`, `instruct_protected`) sets the role for the same
override on protected content; `grant_attempts_beyond` sets who may grant beyond
the hard ceiling.

---

## 6. Agent proposals

### 6.1 How far agents plan without a person

```yaml
policy:
  planning:
    levels: { project: approve, epic: autonomous, ticket: autonomous }
```

| Value | At that level |
|---|---|
| `approve` (default, and for a level not named) | A person approves the plan and every change an agent makes to it |
| `autonomous` | Agents plan, and change their plan, without a person |

One setting covers both, by the level of the run whose plan it is:

| What | At an `autonomous` level | Otherwise |
|---|---|---|
| A plan approval: a decision that `ratifies` | Takes the outcome that ratifies at once, with actor `policy` | A person answers |
| An agent's patch (section 6.2) | Applies, unless another condition holds it | A patch approval |

| Rule | Detail |
|---|---|
| A plan a person wrote | Once a person has submitted an interactive session in a run, every agent patch to that run's plan waits, whatever the level. The approval of what they submitted waits too; the approval of an agent's own later plan, such as a project's list of epics, follows the setting |
| An approval that takes more than a choice | Waits, whatever the level: a plan approval with an interactive session of its own, or one that produces an artifact on the outcome that ratifies |
| Work that does not depend on it | Carries on. A patch travels with its step's report, so only that step's branch waits. A child's patch to its parent holds nothing: the parent carries on, and the change waits until a person answers or the parent's run ends |
| Who sets it | The organisation only: no template, repository file, patch or tool can (P8). There is no team setting |
| Whoever starts a run | May make it stricter, never looser: `approve_plans: true` on the run request (`docs/07` section 5), `--approve-plans`, or the console's start form. It covers the run and the runs it starts |
| When it is read | At each run's start, then carried with the run (section 8). A child run reads it at its own start, and so does a restart of an ended run (section 5), which keeps the ended run's `approve_plans` and that a person wrote its plan |
| What it does not change | The floors, merges into the default branch (F1), questions, interventions, and every other decision. The other conditions below still hold a patch at an `autonomous` level |

The run's timeline shows each plan approval and each plan change made without a
person, with the setting that allowed it, and for a change the agent's reason:
`auto_resolved approve_spec: approved by policy, without a person
(policy.planning.levels.ticket is autonomous)`, and `patch_applied implement:
revision 2, by agent, without a person (policy.planning.levels.ticket is
autonomous): the schema needs a migration`.

### 6.2 What an agent's proposal needs a person for

An agent step with `planning` proposes patches through the engine's
`inspect_plan` and `propose_patch` tools (`docs/04` section 6.1). Every rule
below is the core's, checked when the patch arrives with the step's report; the
tools only shape the call. An agent's proposal becomes a **patch approval**
decision (check 29), rather than being applied, when any of these hold; a library override
always would, though no tool proposes one yet:

| Condition | Why |
|---|---|
| It touches protected content, or leaves a step of it unrun that the run would otherwise run (F3). Protected content is every step marked `protected`, and every step inside a protected fragment, `parallel` or chain, at any depth. A patch touches it by adding, changing or removing a step of it or a route out of one, whatever the operation, and also by removing an unprotected `parallel`, chain or branch with a protected step inside. A step inserted before protected content, from outside it, does not touch it | The workflow marked it as not the agent's to change |
| It adds or changes a step to use a role outside `planning.allowed_roles` | Otherwise an agent could give a new step more access than itself (F10) |
| It adds a `run.child`, or changes one's template, to a template not in the proposer's `planning.templates`; a template given by an expression counts as unlisted. A patch to its own run only | The same reasoning for the child runs an agent may start. A child's patch to its parent is not held to it: the parent does not hold the child step's grant, and consented by starting the child's template (LOG 522) |
| The run's level is not `autonomous` in `planning.levels`, whoever started the run asked that a person approves every plan, or a person wrote this plan in an interactive session (section 6.1) | The organisation decides how far agents plan alone; and what a person wrote is a person's to change |
| It adds a step, or replaces one, whose `planning` is wider than the proposer's: its `targets` are not a subset of the proposer's; or it lists a template outside the proposer's `planning.templates`, when the proposer's lists any. A proposer without `planning` cannot propose (check 27) | Otherwise an agent could give a step more planning authority than its own (F10's reasoning, applied to `planning`; LOG 526) |
| For a child's patch to its parent: any of the above at the parent but `planning.templates`. The parent does not hold the child step's grant, so a step the patch adds or replaces with `planning` is always held | The parent's plan is the parent's level's to protect, so the higher of the two levels decides (LOG 521, 526) |

An agent never changes a step's role (P8): a patch that would is refused. A
proposal that would relax a floor, or that breaks a load check, a cap or a
ceiling, is refused outright, with no decision. An agent is never silently
refused and never silently trusted: it proposes, a person decides, and the
decision is recorded.

---

## 7. The effective policy view

The first design spread one decision across many settings (review finding
5.5). To make the result visible, validation produces, for every merge step and
every decision step, the **effective policy**: the request, the cap, the
result, and which setting decided it.

| Example: a project's merge into `main` | Value | From |
|---|---|---|
| Who merges | The engine, once a person approves | `acme/api` not in `engine_may_merge` |
| Checks required | Yes | `merge.require_checks: true`, locked |
| Tests required | Yes | `merge.require_tested: true`, locked |
| Who may approve the merge | `approver`, 2 people, console only | Approval rule `*.merge_action` |

The view is part of the plan's readable form and of the run start record.
For a running run, `GET /runs/{id}/policy` (the console's Run actions →
Policy in force) gives each decision type of its plan with who may answer and
where the rule comes from, every override key with its roles and whether the
caller holds it, and the attempt limits (`docs/02` section 7, LOG 578).

---

## 8. When configuration changes take effect

| Kind of setting | Takes effect | Why |
|---|---|---|
| Checked by the API at the moment of use: the organisation's rules for who may answer a decision, who may perform an override, chat permissions | Immediately, for running runs too | The API reads current configuration on every request |
| Enforced inside the run: attempt ceilings, locked caps, F1, budgets, `notifications.reminder_interval` | Fixed for the run when it starts and carried in its state (`RunPolicy`, the run start activity's result, passed on at each hand-over). F1 and the locked merge caps are also listed in the run start record as the effective policy view (section 7); the ceilings, budgets and reminder interval are not (LOG 431) | Workflow code cannot read configuration (it would break deterministic replay), so these values are carried in the run's state |
| Library content, a decision type's `default_approval` included | Pinned in the run's lock at start (`docs/08` section 5.1). A later change to a library's approval defaults does not reach a running run; a change to the organisation's own rules does, and they win over the library's | Reproducibility; and a library whose source is down does not block an answer |

To change an in-run value for a running run, a person uses an override: for
ceilings, an attempt grant or a raise of the work-item limit (section 5). There
is no mechanism that pushes new configuration into running runs.

---

## 9. Open questions

| # | Question | Recommendation |
|---|---|---|
| 1 | F1 drops the repository-level setting (the first design read it from the repository's file on the default branch). A repository maintainer who wants the engine to merge into a proof-of-concept repository now asks the organisation | Accept. One place to look, and the repository file is no longer a safety input |
| 2 | Should `min_count` greater than 1 be in version 1? | Yes; the enterprise profile asks for 2 on default-branch merges |

Judgement calls made in this document are in `docs/LOG.md`, entries 25 to 30.
