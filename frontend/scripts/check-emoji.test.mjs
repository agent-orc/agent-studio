// Self-test for the emoji gate (AGT-5426).
//
// Run: node --test scripts/check-emoji.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const CHECKER = fileURLToPath(new URL('./check-emoji.mjs', import.meta.url));
const BOARD = 'src/app/features/board/components/lane/lane.component.html';
const OTHER = 'src/app/features/tokens/tokens.ts';
const BUG = String.fromCodePoint(0x1f41e);
const WARN = String.fromCodePoint(0x26a0);

function run(files, allowlist = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'emoji-'));
  try {
    const all = { ...files, 'scripts/emoji-allowlist.json': JSON.stringify(allowlist) };
    for (const [file, content] of Object.entries(all)) {
      mkdirSync(dirname(join(dir, file)), { recursive: true });
      writeFileSync(join(dir, file), content, 'utf8');
    }
    const result = spawnSync(process.execPath, [CHECKER], { cwd: dir, encoding: 'utf8' });
    return { code: result.status, out: result.stdout + result.stderr };
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test('fails on a new emoji in a board template and names file and line', () => {
  const result = run({ [BOARD]: `<p>Lane</p>\n<span>${BUG}</span>\n` });
  assert.equal(result.code, 1, result.out);
  assert.ok(result.out.includes(`${BOARD}:2 ${BUG}`), result.out);
});

test('fails on a board file even when the allow list names it', () => {
  assert.equal(run({ [BOARD]: BUG }, { [BOARD]: 1 }).code, 1);
});

test('fails when a listed file holds more emoji than its number', () => {
  const result = run({ [OTHER]: `const a = '${BUG}';\nconst b = '${WARN}';\n` }, { [OTHER]: 1 });
  assert.equal(result.code, 1, result.out);
  assert.match(result.out, /has 2 emoji, allowed 1/);
});

test('passes when a listed file holds exactly its number', () => {
  const result = run({ [OTHER]: `'${BUG}'` }, { [OTHER]: 1 });
  assert.equal(result.code, 0, result.out);
  assert.doesNotMatch(result.out, /Update/);
});

test('passes on a smaller number and asks to update the list', () => {
  const fewer = run({ [OTHER]: `'${BUG}'` }, { [OTHER]: 2 });
  assert.equal(fewer.code, 0, fewer.out);
  assert.match(fewer.out, /Update scripts\/emoji-allowlist\.json/);
  assert.ok(fewer.out.includes(`${OTHER}: set 1 (listed 2)`), fewer.out);

  const none = run({ [OTHER]: "'plain'" }, { [OTHER]: 2 });
  assert.equal(none.code, 0, none.out);
  assert.ok(none.out.includes(`${OTHER}: remove the entry`), none.out);
});

test('finds an emoji written as an escape', () => {
  for (const escape of ['\\u{1F41E}', '\\uD83D\\uDC1E', '\\u26A0', '&#x1F41E;', '&#9888;']) {
    assert.equal(run({ [OTHER]: `'${escape}'` }).code, 1, escape);
  }
});

test('ignores specs, fixtures and text symbols', () => {
  const result = run({
    'src/app/a.spec.ts': BUG,
    'src/app/a.fixtures.ts': BUG,
    'src/app/testing/data.ts': BUG,
    [BOARD]: '✓ ↑ × ·',
  });
  assert.equal(result.code, 0, result.out);
});

test('fails on a symbol that is an emoji by default or by variation selector', () => {
  for (const emoji of [0x2705, 0x274c, 0x2728].map((code) => String.fromCodePoint(code)).concat('\u2699\ufe0f')) {
    const result = run({ [OTHER]: `const a = '${emoji}';` });
    assert.equal(result.code, 1, result.out);
    assert.match(result.out, /has 1 emoji, allowed 0/);
  }
  assert.equal(run({ [OTHER]: "const a = '\u2713 \u2699 \u25b6';" }).code, 0);
});
