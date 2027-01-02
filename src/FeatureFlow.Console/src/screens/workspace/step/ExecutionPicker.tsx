/**
 * Which of a step's executions a tab shows; nothing with fewer than two. Picking the latest is null, so that the tab follows
 * the latest again when the step runs once more.
 */
export function ExecutionPicker({ executions, shown, onPick }: {
  executions: readonly number[];
  shown: number;
  onPick: (execution: number | null) => void;
}) {
  if (executions.length < 2) return null;
  const latest = Math.max(...executions);
  return (
    <label class="ff-act-pick">
      Execution{" "}
      <select value={shown} onChange={e => {
        const chosen = Number(e.currentTarget.value);
        onPick(chosen === latest ? null : chosen);
      }}>
        {executions.map(n => (
          <option key={n} value={n}>
            {n}
            {n === latest ? " (latest)" : ""}
          </option>
        ))}
      </select>
    </label>
  );
}
