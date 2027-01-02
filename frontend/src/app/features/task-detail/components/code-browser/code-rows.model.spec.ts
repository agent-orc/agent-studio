import { describe, expect, it } from 'vitest';
import { lineRefOf, parseFileDiff, rowIndexOf, wholeFileRows } from './code-rows.model';

const HEAD = 'diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n+++ b/a.cs\n';

describe('code rows', () => {
  it('numbers both sides and counts the lines left out', () => {
    const { rows, reason } = parseFileDiff(`${HEAD}@@ -41,3 +41,3 @@ class Card\n same\n-old\n+new\n same\n@@ -60 +60,2 @@\n last\n+added\n`);
    expect(reason).toBeNull();
    expect(rows).toEqual([
      { kind: 'gap', lines: 40, context: 'class Card' },
      { kind: 'line', sign: ' ', text: 'same', oldNumber: 41, newNumber: 41 },
      { kind: 'line', sign: '-', text: 'old', oldNumber: 42, newNumber: null },
      { kind: 'line', sign: '+', text: 'new', oldNumber: null, newNumber: 42 },
      { kind: 'line', sign: ' ', text: 'same', oldNumber: 43, newNumber: 43 },
      { kind: 'gap', lines: 16, context: '' },
      { kind: 'line', sign: ' ', text: 'last', oldNumber: 60, newNumber: 60 },
      { kind: 'line', sign: '+', text: 'added', oldNumber: null, newNumber: 61 },
    ]);
  });

  it('reads a changed line that looks like a diff header as a line', () => {
    const { rows } = parseFileDiff(`${HEAD}@@ -1,2 +1,2 @@\n--- a title\n+++ a title\n @@ -1 +1 @@\n`);
    expect(rows.map(row => row.kind === 'line' && row.sign + row.text)).toEqual(['--- a title', '+++ a title', ' @@ -1 +1 @@']);
  });

  it('shows a new and a deleted file with numbers from one', () => {
    const added = parseFileDiff('diff --git a/n b/n\nnew file mode 100644\n--- /dev/null\n+++ b/n\n@@ -0,0 +1,2 @@\n+one\n+two\n\\ No newline at end of file\n');
    expect(added.rows.map(row => row.kind === 'line' && row.newNumber)).toEqual([1, 2]);
    const deleted = parseFileDiff('diff --git a/n b/n\ndeleted file mode 100644\n--- a/n\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-one\n-two\n');
    expect(deleted.rows.map(row => row.kind === 'line' && row.oldNumber)).toEqual([1, 2]);
    expect(deleted.reason).toBeNull();
  });

  it.each([
    ['Binary files a/x.png and b/x.png differ', 'This is a binary file, so there is no text to show.'],
    ['similarity index 100%\nrename from a\nrename to b', 'The file was moved and its text did not change.'],
    ['new file mode 100644', 'The file is empty.'],
    ['old mode 100644\nnew mode 100755', 'Only the access rights of the file changed.'],
  ])('says why %j has no lines', (body, reason) => {
    expect(parseFileDiff(`diff --git a/x b/x\n${body}\n`)).toEqual({ rows: [], reason });
  });

  it('keeps the lines before the size limit and says that the rest is missing', () => {
    const { rows } = parseFileDiff(`${HEAD}@@ -1,90 +1,90 @@\n one\n\\ Agent Studio: patch truncated at the per-file limit\n`);
    expect(rows.map(row => row.kind)).toEqual(['line', 'note']);
  });

  it('marks the added lines in the whole file and finds a row by its line', () => {
    const diff = parseFileDiff(`${HEAD}@@ -1,2 +1,2 @@\n one\n-two\n+TWO\n`).rows;
    const rows = wholeFileRows('one\r\nTWO\r\n', diff);
    expect(rows.map(row => row.kind === 'line' && row.sign + row.text)).toEqual([' one', '+TWO']);
    expect(rowIndexOf(rows, { side: 'new', number: 2 })).toBe(1);
    expect(rowIndexOf(diff, { side: 'old', number: 2 })).toBe(1);
    expect(rowIndexOf(rows, { side: 'new', number: 99 })).toBe(-1);
    expect(rowIndexOf(rows, null)).toBe(-1);
    expect(lineRefOf({ kind: 'note', text: '' })).toBeNull();
  });
});
