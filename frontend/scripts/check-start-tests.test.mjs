// Self-test for the start test gate and the start test generator (AGT-5524).
//
// Run: node --test scripts/check-start-tests.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const CHECKER = fileURLToPath(new URL('./check-start-tests.mjs', import.meta.url));
const GENERATOR = fileURLToPath(new URL('./generate-smoke-specs.mjs', import.meta.url));
const APP = 'src/app/demo/demo.component.spec.ts';
const LIBRARY = 'projects/studio-ui/src/components/demo/demo.component.spec.ts';

function inDirectory(files, use) {
  const dir = mkdtempSync(join(tmpdir(), 'start-tests-'));
  try {
    for (const [file, content] of Object.entries(files)) {
      mkdirSync(dirname(join(dir, file)), { recursive: true });
      writeFileSync(join(dir, file), content, 'utf8');
    }
    return use(dir);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

function node(script, cwd) {
  const result = spawnSync(process.execPath, [script], { cwd, encoding: 'utf8' });
  return { code: result.status, out: result.stdout + result.stderr };
}

for (const text of ['TestBed setup skipped', 'initial render skipped']) {
  for (const file of [APP, LIBRARY]) {
    test(`fails on "${text}" in ${file} and names the line`, () => {
      const result = inDirectory({ [file]: `it('starts', () => {\n  console.warn('Demo ${text}:');\n});\n` },
        (dir) => node(CHECKER, dir));
      assert.equal(result.code, 1, result.out);
      assert.ok(result.out.includes(`${file}:2 contains "${text}"`), result.out);
    });
  }
}

test('passes on a spec without the texts and ignores other files', () => {
  const result = inDirectory({
    [APP]: "it('starts', () => { fixture.detectChanges(); });\n",
    'src/app/demo/demo.component.ts': "const note = 'initial render skipped';\n",
  }, (dir) => node(CHECKER, dir));
  assert.equal(result.code, 0, result.out);
  assert.match(result.out, /scanned 1 spec files/);
});

test('the generator writes a start test that catches nothing and seeds required inputs', () => {
  inDirectory({
    'src/app/demo/demo.component.ts': [
      "@Component({ selector: 'app-demo', templateUrl: './demo.component.html' })",
      'export class DemoComponent {',
      '  readonly name = input.required<string>();',
      '  readonly rows = input.required<readonly Row[]>();',
      '  readonly task = input.required<TaskInfo>();',
      '}',
      '',
    ].join('\n'),
  }, (dir) => {
    for (const args of [['init', '-q'], ['add', '.']]) {
      assert.equal(spawnSync('git', args, { cwd: dir }).status, 0, `git ${args[0]}`);
    }
    const generated = node(GENERATOR, dir);
    assert.equal(generated.code, 0, generated.out);

    const spec = readFileSync(join(dir, APP), 'utf8');
    assert.doesNotMatch(spec, /\b(try|catch)\b/);
    assert.match(spec, /^ {4}fixture\.detectChanges\(\);$/m);
    assert.ok(spec.includes("setInput('name', 'demo');"), spec);
    assert.ok(spec.includes("setInput('rows', []);"), spec);
    assert.match(spec, /setInput\('task', undefined\); \/\/ Replace: TaskInfo/);
    assert.equal(node(CHECKER, dir).code, 0);
  });
});
