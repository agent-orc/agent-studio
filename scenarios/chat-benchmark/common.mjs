import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, mkdirSync, writeFileSync, renameSync, readdirSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { performance } from 'node:perf_hooks';

export const root = dirname(fileURLToPath(import.meta.url));
export const scripts = JSON.parse(readFileSync(join(root, 'scripts.json'), 'utf8'));
export const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
export function fixtureChecksum() {
  const manifest = readFileSync(join(root, 'fixtures/X1.sha256'), 'utf8');
  for (const line of manifest.trim().split('\n')) {
    const [expected, name] = line.split('  ');
    const actual = createHash('sha256').update(readFileSync(join(root, 'fixtures/X1', name))).digest('hex');
    if (actual !== expected) throw new Error(`Fixture mismatch: ${name}`);
  }
  return createHash('sha256').update(manifest).digest('hex');
}
// Match the sorted GNU sha256sum manifest, including the ./ path prefix.
export function treeChecksum(directory) {
  const files = readdirSync(directory, { recursive: true, withFileTypes: true })
    .filter(entry => entry.isFile() || entry.isSymbolicLink())
    .map(entry => './' + join(entry.parentPath, entry.name).slice(directory.length + 1))
    .sort();
  const manifest = files.map(file => {
    const hash = createHash('sha256').update(readFileSync(join(directory, file))).digest('hex');
    return `${hash}  ${file}\n`;
  }).join('');
  return createHash('sha256').update(manifest).digest('hex');
}
export const x2Checksum = '6986300ba1bd88111c1b4bc003fef9bdf854f3802986b62fbc6ca8bd5de1542d';
export function createRun(variant, details) {
  if (!/^[a-zA-Z0-9._-]+$/.test(variant)) throw new Error('Invalid variant name');
  const checksum = fixtureChecksum();
  const x2 = treeChecksum(join(root, 'fixtures/x2'));
  if (x2 !== x2Checksum) throw new Error('X2 fixture mismatch');
  const seedCommit = execFileSync('git', ['log', '-1', '--format=%H', '--', 'scripts/seed-demo-workspace.mjs'], { cwd: join(root, '../..'), encoding: 'utf8' }).trim();
  const checkout = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim();
  const startedAt = new Date().toISOString();
  const dir = join(root, 'runs', `${startedAt.replace(/[:.]/g, '-')}-${variant}`);
  mkdirSync(join(root, "runs"), { recursive: true });
  mkdirSync(dir, { recursive: false });
  const run = {
    schemaVersion: 1, startedAt, variant, fixture: 'X1', fixtureChecksum: checksum,
    checkout, fixtures: { X1: checksum, X2: x2, X3: { seedCommit } },
    ...details, scenarios: []
  };
  const save = () => {
    writeFileSync(join(dir, 'run.json.tmp'), JSON.stringify(run, null, 2) + '\n');
    renameSync(join(dir, 'run.json.tmp'), join(dir, 'run.json'));
  };
  save();
  return { dir, run, save };
}
export function clockTurn(message) {
  const start = performance.now();
  const turn = { message, sentAt: new Date().toISOString(), firstEventSeconds: null, firstOutputSeconds: null, firstTextSeconds: null, firstArtifactSeconds: null, endSeconds: null, stopSeconds: null, status: 'running', metadata: {} };
  return { turn, elapsed: () => (performance.now() - start) / 1000 };
}
export function htmlAnswer(text) {
  return [...text.matchAll(/```html\s*([\s\S]*?)```/gi)].at(-1)?.[1] ?? (/^\s*(<!doctype html|<html\b)/i.test(text) ? text : null);
}
export function unsupported(reason) { return { status: 'not supported', reason }; }
