import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import test from 'node:test';

const script = 'scripts/check-doc-index.mjs';
const baseline = 'scripts/doc-index-baseline.txt';

function fixture(t, paths = '') {
  const root = mkdtempSync(join(tmpdir(), 'docs-index-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', windowsHide: true }).trim();
  const write = (file, content = '') => {
    mkdirSync(join(root, dirname(file)), { recursive: true });
    writeFileSync(join(root, file), content);
  };
  write('README.md', '[Start folder](docs/start/)\n');
  write('docs/start/README.md', '[Start](README.md)\n');
  write(baseline, paths);
  copyFileSync(join(import.meta.dirname, 'check-doc-index.mjs'), join(root, script));
  git('init', '--quiet');
  git('add', '--', baseline);
  const base = git('write-tree');
  const run = (...args) => spawnSync(process.execPath, [script, '--base', base, ...args], {
    cwd: root,
    encoding: 'utf8',
    windowsHide: true,
  });
  return { write, run };
}

test('fails for new gaps and stale entries, then passes when the baseline shrinks', (t) => {
  const { write, run } = fixture(t, 'docs/start/README.md\n');
  assert.equal(run().status, 0);

  write('docs/start/new.md');
  const unlisted = run();
  assert.equal(unlisted.status, 1);
  assert.match(unlisted.stderr, /^Unlisted path: docs\/start\/new\.md$/m);

  write(baseline, 'docs/start/README.md\ndocs/start/new.md\n');
  const addition = run();
  assert.equal(addition.status, 1);
  assert.match(addition.stderr, /^Baseline entry added .* docs\/start\/new\.md$/m);

  write(baseline, 'docs/start/README.md\n');
  write('README.md', '[Start](docs/start/README.md)\n[New](docs/start/new.md)\n');
  const stale = run();
  assert.equal(stale.status, 1);
  assert.match(stale.stderr, /^Stale baseline entry .* docs\/start\/README\.md$/m);

  write(baseline);
  assert.equal(run().status, 0);
});

test('counts actual index links to documents and incoming links to root folders', (t) => {
  const { write, run } = fixture(t);
  write('README.md', '[Start](docs/start/README.md)\n');
  write('docs/start/README.md', [
    '[Topic](../topic/)',
    '[New root landing](../new-root/index.html#top)',
    '[`Markdown label`](<../topic/with space.md> "Optional title")',
    '[Reference][local]',
    '[local]: ../topic/reference.md?query#anchor',
    '[unused]: ../topic/unlisted.md',
    '![Image](../topic/unlisted.md)',
    '[External](https://example.test/docs/topic/unlisted.md)',
    '<!-- [Hidden](../topic/unlisted.md) -->',
    '`[Code](../topic/unlisted.md)`',
    '```md',
    '[Fence](../topic/unlisted.md)',
    '```',
  ].join('\n'));
  write('docs/topic/with space.md', '[Ordinary cross-link](unlisted.md)\n');
  write('docs/topic/reference.md');
  write('docs/topic/unlisted.md');
  write('docs/topic/from-html.md');
  write('docs/new-root/index.html', '<a href="../topic/from-html.md#section">Evidence</a>');
  write('docs/isolated/README.md', '[Self](README.md)\n[Inside](inside.md)\n');
  write('docs/isolated/inside.md');

  const findings = run('--list');
  assert.equal(findings.status, 0, findings.stderr);
  assert.deepEqual(findings.stdout.trim().split('\n'), [
    'docs/isolated/',
    'docs/isolated/README.md',
    'docs/topic/unlisted.md',
  ]);
});
