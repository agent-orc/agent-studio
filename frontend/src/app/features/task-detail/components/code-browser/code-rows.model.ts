import type { CodeLineRef } from '../../../../core/navigation/task-code-route';

/** One row of the code area. */
export type CodeRow =
  | { readonly kind: 'line'; readonly sign: '+' | '-' | ' '; readonly text: string;
      readonly oldNumber: number | null; readonly newNumber: number | null }
  /** Lines the diff leaves out; `context` is the function or class git names after the hunk. */
  | { readonly kind: 'gap'; readonly lines: number | null; readonly context: string }
  | { readonly kind: 'note'; readonly text: string };

export interface ParsedDiff {
  readonly rows: readonly CodeRow[];
  /** Why there are no lines to show, in one sentence. */
  readonly reason: string | null;
}

const HUNK = /^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@ ?(.*)$/;

/** Turns the unified diff of one file into rows. */
export function parseFileDiff(diff: string): ParsedDiff {
  const rows: CodeRow[] = [];
  let reason: string | null = null;
  let sections = 0;
  let oldNumber = 0;
  let newNumber = 0;
  // Lines the running hunk still holds. A header inside them is a line of the file.
  let oldLeft = 0;
  let newLeft = 0;
  const lines = diff.replace(/\r\n/g, '\n').split('\n');
  if (lines.at(-1) === '') lines.pop();

  for (const line of lines) {
    if (oldLeft > 0 || newLeft > 0) {
      const sign = line[0] === '+' || line[0] === '-' ? line[0] : ' ';
      if (line[0] !== '\\') {
        rows.push({ kind: 'line', sign, text: line.slice(1),
          oldNumber: sign === '+' ? null : oldNumber++, newNumber: sign === '-' ? null : newNumber++ });
        if (sign !== '+') oldLeft--;
        if (sign !== '-') newLeft--;
        continue;
      }
    }
    if (line.startsWith('\\')) {
      if (line.includes('truncated')) {
        rows.push({ kind: 'note', text: 'The rest of this diff is not shown because it is over the size limit.' });
        oldLeft = newLeft = 0;
      }
      continue;
    }
    const hunk = HUNK.exec(line);
    if (hunk) {
      const start = Number(hunk[3]);
      const size = Number(hunk[4] ?? 1);
      // A hunk without new lines names the line before it.
      const first = size === 0 ? start + 1 : start;
      const skipped = first - (newNumber || 1);
      if (skipped > 0 || hunk[5].trim()) {
        rows.push({ kind: 'gap', lines: skipped > 0 ? skipped : null, context: hunk[5].trim() });
      }
      oldNumber = Number(hunk[1]) + (hunk[2] === '0' ? 1 : 0);
      newNumber = first;
      oldLeft = Number(hunk[2] ?? 1);
      newLeft = size;
    } else if (line.startsWith('diff --git ')) {
      // Commits without one shared base list a file once for each commit.
      if (sections++ && rows.length) rows.push({ kind: 'note', text: 'The same file in another commit of this card.' });
      oldNumber = newNumber = 0;
    } else if (/^(Binary files |GIT binary patch)/.test(line)) {
      reason = 'This is a binary file, so there is no text to show.';
    } else if (line.startsWith('similarity index 100%')) {
      reason = 'The file was moved and its text did not change.';
    } else if (/^new file mode|^deleted file mode/.test(line)) {
      reason ??= 'The file is empty.';
    } else if (line.startsWith('new mode ')) {
      reason ??= 'Only the access rights of the file changed.';
    }
  }
  const shown = rows.some(row => row.kind === 'line');
  return { rows, reason: shown ? null : reason };
}

/** The whole file as rows. Lines the change added keep their sign. */
export function wholeFileRows(content: string, diff: readonly CodeRow[]): CodeRow[] {
  const added = new Set(diff.flatMap(row => row.kind === 'line' && row.sign === '+' ? [row.newNumber] : []));
  const lines = content.replace(/\r\n/g, '\n').split('\n');
  if (lines.length > 1 && lines.at(-1) === '') lines.pop();
  return lines.map((text, index) => ({
    kind: 'line', sign: added.has(index + 1) ? '+' : ' ', text, oldNumber: null, newNumber: index + 1,
  }));
}

/** The reference of a row, or null for a row that is no line. */
export function lineRefOf(row: CodeRow | undefined): CodeLineRef | null {
  if (row?.kind !== 'line') return null;
  if (row.newNumber !== null) return { side: 'new', number: row.newNumber };
  return row.oldNumber === null ? null : { side: 'old', number: row.oldNumber };
}

/** Index of the row a line reference names, or -1. */
export function rowIndexOf(rows: readonly CodeRow[], line: CodeLineRef | null): number {
  if (!line) return -1;
  return rows.findIndex(row => {
    const ref = lineRefOf(row);
    return ref?.side === line.side && ref.number === line.number;
  });
}
