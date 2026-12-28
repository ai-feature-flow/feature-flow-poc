# Implement the ticket

Implement **{{ ticket_id }}**, a small change, from its ticket. There is no
separate plan: the ticket is your specification.

## Inputs

| Input | Use |
|---|---|
| The ticket, `/ff/inputs/ticket.md` | What is asked, read from the tracker when this step started |
| The run context, when present | What a previous attempt did and why it was sent back |

## Procedure

1. Read the ticket, then the code it concerns. If something is unclear and a
   person's answer would settle it, ask with `ask_human`.
2. Start from the current checkout. On rework, keep the earlier commits and work
   from what is there.
3. Make the change, following the repository's conventions, and nothing the
   ticket does not ask for. Add or update tests that show the new behaviour,
   unless no test can observe it. Add commits; do not rewrite history.
4. Run the repository's declared test tiers that can run in your sandbox. A tier
   whose manifest entry has `targets: [ci]` runs only in CI, after you report: do
   not install a toolchain to run it.
5. Commit everything. Check that `git status --porcelain` prints nothing.

The engine runs the tests itself at your commit, and a reviewer judges the change
against the ticket.

## Report

| Outcome | When | Artifacts |
|---|---|---|
| `implemented` | The ticket is implemented and the checkout is clean | None |
| `blocked` | There is no ticket, it conflicts with itself or the code, it is too large to deliver without a plan, or a tool is unavailable. Say what is needed | None |
