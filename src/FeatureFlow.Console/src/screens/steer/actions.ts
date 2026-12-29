import { api, read, type Schema } from "../../api/client";
import { runKey, useLive } from "../../api/live";

/**
 * What the caller may do at each step of a run now (GET /runs/{id}/actions): the engine's rules and the caller's roles, with
 * the reason for each action refused. The console holds none of these rules.
 */
export type Actions = Schema<"RunActionsView">;

/** An override key used on a step. */
export type ActionKey = "breakpoint" | "skip" | "grant_attempts" | "go_to" | "replan" | "amend" | "change_role" | "instruct";

/** The least time between two reads on the run's changes, in milliseconds: each one asks the run itself. */
const throttle = 2000;

/** The run's actions, read again on its changes, since what it takes depends on what it is doing. */
export const useActions = (runId: string) =>
  useLive([runKey(runId)], () => read(api.GET("/runs/{id}/actions", { params: { path: { id: runId } } })), throttle);

/** A step's own part of the run's actions, if the run knows the step. */
export const stepActions = (actions: Actions, stepId: string) => actions.steps.find(s => s.step_id === stepId);

/** Why an action at a step is refused now, in the API's words, or undefined when it is not. */
export const refusal = (actions: Actions | undefined, key: ActionKey, stepId: string): string | undefined =>
  actions && (actions.refused[key] ?? stepActions(actions, stepId)?.refused[key]);
