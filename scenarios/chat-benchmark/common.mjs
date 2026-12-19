import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, mkdirSync, writeFileSync, renameSync } from 'node:fs';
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
export function createRun(variant, details) {
  if (!/^[a-zA-Z0-9._-]+$/.test(variant)) throw new Error('Invalid variant name');
  const checksum = fixtureChecksum();
  const checkout = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim();
  const startedAt = new Date().toISOString();
  const dir = join(root, 'runs', `${startedAt.replace(/[:.]/g, '-')}-${variant}`);
  mkdirSync(join(root, "runs"), { recursive: true });
  mkdirSync(dir, { recursive: false });
  const run = {
    schemaVersion: 1, startedAt, variant, fixture: 'X1', fixtureChecksum: checksum,
    checkout,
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
