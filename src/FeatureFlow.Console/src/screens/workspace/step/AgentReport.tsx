import { useState } from "preact/hooks";
import type { Schema } from "../../../api/client";
import { Age } from "../../../ui/Age";
import { Markdown } from "../../../ui/Markdown";
import { firstLine } from "../../viewer/Transcript";
import { ExecutionPicker } from "./ExecutionPicker";

type Turn = Schema<"TranscriptTurn">;

/** What a tool call is on, where the agent gave no summary of it: its first argument that is text, such as a file's path. */
function subject(json: string | null | undefined): string {
  try {
    return firstLine(Object.values(JSON.parse(json ?? "{}") as object).find(v => typeof v === "string"));
  } catch {
    return ""; // Arguments cut at their cap are not JSON.
  }
}

/** A turn in one line. */
function inWords(turn: Turn | null | undefined): string {
  if (!turn) return "Working";
  if (turn.tool) {
    const { name, summary, arguments: given, output } = turn.tool;
    const on = summary ? firstLine(summary) : subject(given);
    return `${output === null || output === undefined ? "Running" : "Ran"} ${name}${on && `: ${on}`}`;
  }
  const text = firstLine(turn.text);
  return turn.kind === "message" ? `Said: ${text}` : turn.kind === "reasoning" ? `Thinking: ${text}` : text;
}

/**
 * The top of an agent step's Overview, for the execution in view: while its agent works, what it is doing, when it was last
 * active and any model requests failing in a row; once it has finished, the summary of its accepted report. The latest
 * execution is in view until the person picks another.
 */
export function AgentReport({ executions, now }: {
  executions: readonly Schema<"StepExecutionView">[];
  now: Schema<"AgentNowView"> | null | undefined;
}) {
  const [picked, setPicked] = useState<number | null>(null);
  const latest = executions.at(-1);
  const shown = executions.find(x => x.number === picked) ?? latest;
  if (!shown) return null;
  const summary = shown.reports.filter(r => r.accepted).at(-1)?.summary;
  return (
    <section class="ff-agent" aria-label="Agent">
      <ExecutionPicker executions={executions.map(x => x.number)} shown={shown.number} onPick={setPicked} />
      {shown.ended_at ? (
        summary ? <Markdown source={summary} /> : <p class="ff-muted">Execution {shown.number} ended with no summary from the agent.</p>
      ) : (
        shown === latest && now && (
          <>
            <p class="ff-text">
              {inWords(now.turn)}
              {now.active_at && (
                <span class="ff-muted">
                  {" "}· last active <Age at={now.active_at} />
                </span>
              )}
            </p>
            {now.failed_model_requests > 0 && (
              <p class="ff-text ff-state-problem">
                Model requests are failing: {now.failed_model_requests} in a row. Latest error: {now.model_error}.
              </p>
            )}
          </>
        )
      )}
    </section>
  );
}
