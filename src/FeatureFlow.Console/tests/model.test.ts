// Unit tests of the run tree's states (src/screens/workspace/tree/model.ts), run by `npm test` and so by `npm run build`.
import assert from "node:assert/strict";
import { test } from "node:test";
import { build, flatten, type Node } from "../src/screens/workspace/tree/model.ts";

type Step = { id: string; status: string; nothing_to_do?: string; skipped_with?: string };

/** The rows of a run of one group, `loop`, holding `steps` (a step named `inner.x` sits in the group `loop.inner`), by label. */
function rows(steps: readonly Step[], status = "running"): Map<string, Node> {
  const inner = steps.some(s => s.id.startsWith("inner."));
  const tree = {
    root: {
      run: { run_id: "r", status, title: "A run" },
      plan: {
        run_id: "r",
        revision: 1,
        steps: steps.map(s => ({ form: "action", what: "x", outcomes: [], ...s, id: `loop.${s.id}`, parent: s.id.startsWith("inner.") ? "loop.inner" : "loop" })),
        groups: [{ id: "loop", parent: null, kind: "fragment", label: "loop" }, ...(inner ? [{ id: "loop.inner", parent: "loop", kind: "fragment", label: "inner" }] : [])],
      },
      plan_note: null,
      waits: [],
      children: [],
    },
  };
  return new Map(flatten(build(tree as unknown as Parameters<typeof build>[0])).map(n => [n.label, n]));
}

const loop = (steps: readonly Step[], status?: string) => rows(steps, status).get("loop")!;

test("a group whose steps have all finished is done", () => {
  assert.equal(loop([{ id: "a", status: "done(passed)" }, { id: "b", status: "done(passed)" }]).state, "done");
});

test("a loop that ended early is done, in a run that goes on and in one that has ended", () => {
  const steps = [{ id: "triage", status: "done(triaged)" }, { id: "person", status: "pending" }, { id: "fix", status: "done(fixed)" }];
  assert.equal(loop(steps).state, "done");
  assert.equal(loop(steps, "completed").state, "done");
  assert.equal(loop(steps).note, "3 steps: 2 done, 1 not started");
});

test("a group with a failed step is in trouble, not done", () => {
  for (const status of ["exhausted", "escalated", "cancelled", "interrupted"])
    for (const run of ["running", "failed"]) assert.equal(loop([{ id: "a", status: "done(passed)" }, { id: "b", status }], run).state, "problem", `${status} in a ${run} run`);
});

test("a group is not done while a step in it runs or waits, or before any has run", () => {
  assert.equal(loop([{ id: "a", status: "done(passed)" }, { id: "b", status: "running" }]).state, "running");
  assert.equal(loop([{ id: "a", status: "done(passed)" }, { id: "b", status: "retrying" }]).state, "running");
  assert.equal(loop([{ id: "a", status: "done(passed)" }, { id: "b", status: "waiting(gate)" }]).state, "waits");
  assert.equal(loop([{ id: "a", status: "pending" }, { id: "b", status: "pending" }]).state, "pending");
});

test("a group whose step the run's end cut off is not done, nor is the group around it", () => {
  const all = rows([{ id: "a", status: "done(passed)" }, { id: "inner.b", status: "done(passed)" }, { id: "inner.c", status: "running" }], "failed");
  assert.equal(all.get("inner")!.state, "pending");
  assert.equal(all.get("loop")!.state, "pending");
});

test("a step that had nothing to do is skipped, with its reason, and its group is done", () => {
  const all = rows([{ id: "tests", status: "done(passed)" }, { id: "analysis", status: "done(passed)", nothing_to_do: "no analyser set up" }]);
  assert.equal(all.get("analysis")!.state, "skipped");
  assert.equal(all.get("analysis")!.note, "Skipped: no analyser set up");
  assert.equal(all.get("loop")!.state, "done");
  assert.equal(all.get("loop")!.note, "2 steps: 1 done, 1 skipped");
  assert.equal(loop([{ id: "analysis", status: "done(passed)", nothing_to_do: "no analyser set up" }]).state, "skipped");
});

test("a step a person skipped keeps its own state", () => {
  const step = rows([{ id: "analysis", status: "done(passed)", skipped_with: "passed" }]).get("analysis")!;
  assert.equal(step.state, "done");
  assert.equal(step.note, "");
});
