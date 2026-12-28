# Plan the epic's tickets

Divide the epic into tickets and write the acceptance criteria each ticket owns.
You change no code. The work list you write becomes the ticket runs, with no
agent in between.

## Inputs

| Input | Use |
|---|---|
| `requirements` | The epic's requirements, from its design step |
| `contract` | The epic's design: the tickets deliver it |
| Earlier work list and the last validation report, when present | The last plan's validation; on rework after `invalid`, why the plan failed |
| `previous/work_list` and `previous/child_requirements`, when present | Your last plan: this execution revises it |

## Procedure

1. Read the `solution_design` and `verification` skills, then the inputs.
2. Derive cohesive tickets from the design, each reviewable on its own. Give each
   a short stable `name` (snake_case), a `title`, its `repositories` (only the
   epic's repository: each run delivers one), a concrete `boundary`, and in
   `depends_on` the names of the tickets whose merged work it needs. It starts
   only when they have merged, and not at all if one fails; the others run side
   by side, so name only real dependencies. Where the epic needs integration
   capability (an integration environment or an integration tier), plan it as
   tickets that the work needing it depends on.
3. Write `child_requirements.yaml` (a delivery plan) with
   `scope: { kind: epic, id: <the epic's scope id> }`, exactly the scope of the
   epic's requirements. For every epic requirement write one or more acceptance
   criteria supporting it. Give each criterion exactly one `owner`: the ticket
   whose boundary delivers it, or the epic itself only when the epic's own
   integration run can prove it. Owned criteria carry no verification methods:
   the owning ticket adds them.
4. **Every ticket must own at least one criterion**, or it cannot run. For work
   with no natural criterion (configuration, tooling), write one a unit or
   component test can show, or fold the work into a ticket that owns one.
5. Write `work_list.yaml` with `level: ticket` and one item per ticket. In each
   item's `owns`, list the criteria it owns. Put the tracker key in
   `tracker_issue` where you created or found one.
6. **Revising a plan.** When `previous/...` inputs are present, start from them.
   Keep what still stands: ticket names, criterion ids and completed tickets'
   boundaries. Change only what the problem requires (a failed ticket, the
   validation report or a person's reason in the run context) and what depends
   on it, adding tickets or criteria as needed. A ticket whose item is unchanged
   is not run again; a changed or new item runs as a new ticket. Changing a
   completed ticket's item runs it again on its merged work; dropping one does
   not undo it. `depends_on` is part of the item: leave a completed ticket's as
   it is, and keep the tickets it names. Never drop a
   criterion only to get past the problem. List in each document's `changes`
   what changed and why; leave `changes` out of a first plan.

## Report

| Outcome | When | Artifacts |
|---|---|---|
| `planned` | Both documents are written and every ticket owns a criterion | `work_list.yaml` as `work_list`; `child_requirements.yaml` as `child_requirements` |
| `blocked` | The design cannot be divided as it stands. Say what must change | None |
