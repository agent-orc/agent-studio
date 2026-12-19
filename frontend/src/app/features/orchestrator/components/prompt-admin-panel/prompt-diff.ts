/** One line of the default-vs-override diff in the prompt detail. */
export interface PromptDiffLine {
  kind: 'same' | 'added' | 'removed';
  prefix: string;
  text: string;
}

/**
 * Line diff of a shipped default against an override: an LCS diff, or a
 * prefix/suffix diff for very long prompts.
 */
export function buildPromptDiff(defaultText: string, overrideText: string): PromptDiffLine[] {
  const oldLines = splitLines(defaultText);
  const newLines = splitLines(overrideText);
  if (oldLines.length > 700 || newLines.length > 700) {
    return buildCompactDiff(oldLines, newLines);
  }

  const table = Array.from(
    { length: oldLines.length + 1 },
    () => new Uint16Array(newLines.length + 1)
  );
  for (let i = oldLines.length - 1; i >= 0; i--) {
    for (let j = newLines.length - 1; j >= 0; j--) {
      table[i][j] = oldLines[i] === newLines[j]
        ? table[i + 1][j + 1] + 1
        : Math.max(table[i + 1][j], table[i][j + 1]);
    }
  }

  const lines: PromptDiffLine[] = [];
  let i = 0;
  let j = 0;
  while (i < oldLines.length && j < newLines.length) {
    if (oldLines[i] === newLines[j]) {
      lines.push({ kind: 'same', prefix: ' ', text: oldLines[i] });
      i++;
      j++;
    } else if (table[i + 1][j] >= table[i][j + 1]) {
      lines.push({ kind: 'removed', prefix: '-', text: oldLines[i++] });
    } else {
      lines.push({ kind: 'added', prefix: '+', text: newLines[j++] });
    }
  }
  while (i < oldLines.length) lines.push({ kind: 'removed', prefix: '-', text: oldLines[i++] });
  while (j < newLines.length) lines.push({ kind: 'added', prefix: '+', text: newLines[j++] });
  return lines;
}

function buildCompactDiff(oldLines: string[], newLines: string[]): PromptDiffLine[] {
  let prefix = 0;
  while (
    prefix < oldLines.length &&
    prefix < newLines.length &&
    oldLines[prefix] === newLines[prefix]
  ) {
    prefix++;
  }

  let suffix = 0;
  while (
    suffix < oldLines.length - prefix &&
    suffix < newLines.length - prefix &&
    oldLines[oldLines.length - suffix - 1] === newLines[newLines.length - suffix - 1]
  ) {
    suffix++;
  }

  const lines: PromptDiffLine[] = [];
  for (let i = 0; i < prefix; i++) lines.push({ kind: 'same', prefix: ' ', text: oldLines[i] });
  for (let i = prefix; i < oldLines.length - suffix; i++) {
    lines.push({ kind: 'removed', prefix: '-', text: oldLines[i] });
  }
  for (let i = prefix; i < newLines.length - suffix; i++) {
    lines.push({ kind: 'added', prefix: '+', text: newLines[i] });
  }
  for (let i = oldLines.length - suffix; i < oldLines.length; i++) {
    lines.push({ kind: 'same', prefix: ' ', text: oldLines[i] });
  }
  return lines;
}

function splitLines(text: string): string[] {
  return text.replace(/\r\n/g, '\n').split('\n');
}
