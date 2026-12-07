import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';

const prepare = fileURLToPath(new URL('../.agent-studio/prepare', import.meta.url));

for (const [label, browsersPath] of [
  ['unset', undefined],
  ['empty', ''],
  ['configured', 'browser cache'],
]) {
  test(`preparation invokes Chromium installation with the browser cache path ${label}`, () => {
    const root = mkdtempSync(path.join(tmpdir(), 'studio-prepare-'));
    try {
      mkdirSync(path.join(root, 'frontend'));
      mkdirSync(path.join(root, 'scripts'));
      writeFileSync(path.join(root, 'scripts/npm-frontend.sh'), 'test "$*" = "ci --prefer-offline"\n');
      writeFileSync(path.join(root, 'dotnet'), '#!/bin/sh\ntest "$1" = restore\n', { mode: 0o755 });
      writeFileSync(path.join(root, 'npx'), `#!/bin/sh
set -eu
test "${'$'}{PWD##*/}" = frontend
test "$*" = "playwright install chromium"
printf 'browser cache: <%s>\\n' "${'$'}{PLAYWRIGHT_BROWSERS_PATH-unset}"
`, { mode: 0o755 });

      const env = { PATH: root + path.delimiter + process.env.PATH };
      if (browsersPath !== undefined) env.PLAYWRIGHT_BROWSERS_PATH = browsersPath;
      const result = spawnSync('sh', [prepare], {
        cwd: root, env, encoding: 'utf8', windowsHide: true, timeout: 5000,
      });
      assert.ifError(result.error);
      assert.equal(result.status, 0, result.stderr);
      assert.equal(result.stdout, `browser cache: <${browsersPath ?? 'unset'}>\n`);
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  });
}
