import { execFileSync, spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const frontend = fileURLToPath(new URL('../../', import.meta.url));
const baselineFile = new URL('./unused-code-baseline.json', import.meta.url);
const exportKinds = ['exports', 'types', 'nsExports', 'nsTypes'];
const baseline = JSON.parse(readFileSync(baselineFile, 'utf8'));

function findUnusedCode() {
  const report = execFileSync(process.execPath, [
    'node_modules/knip/bin/knip.js',
    '--config', 'knip.config.ts',
    '--include', ['files', ...exportKinds].join(','),
    '--reporter', 'json',
    '--no-exit-code',
    '--no-config-hints',
  ], { cwd: frontend, encoding: 'utf8', maxBuffer: 8 * 1024 * 1024 });

  const files = new Set();
  const exports = new Set();
  for (const issue of JSON.parse(report).issues) {
    const file = issue.file.replaceAll('\\', '/');
    if (!/^(src|projects|e2e)\/.*\.ts$/.test(file)) continue;
    if (issue.files.length) files.add(file);
    for (const kind of exportKinds) {
      for (const { name } of issue[kind]) exports.add(`${file}#${name}`);
    }
  }
  return { files, exports };
}

function git(args) {
  const result = spawnSync('git', args, { cwd: frontend, encoding: 'utf8', windowsHide: true });
  return result.status === 0 ? result.stdout.trim() : null;
}

function previousBaselines() {
  // The parent and integration merge bases also catch additions committed with the source change.
  const revisions = new Set(['HEAD', 'HEAD^1']);
  for (const branch of ['develop', 'origin/develop']) {
    const base = git(['merge-base', 'HEAD', branch]);
    if (base) revisions.add(base);
  }
  return [...revisions].flatMap(revision => {
    const contents = git(['show', `${revision}:frontend/scripts/lint/unused-code-baseline.json`]);
    return contents ? [JSON.parse(contents)] : [];
  });
}

const current = findUnusedCode();
const previous = previousBaselines();
const problems = new Set();
for (const [kind, label] of [['files', 'file'], ['exports', 'export']]) {
  const recorded = new Set(baseline[kind]);
  for (const entry of [...current[kind]].sort()) {
    if (!recorded.has(entry)) problems.add(`New unused ${label}: ${entry}`);
  }
  for (const entry of recorded) {
    if (!current[kind].has(entry)) problems.add(`Stale baseline ${label}: ${entry}`);
    if (previous.some(snapshot => !snapshot[kind].includes(entry))) {
      problems.add(`Added baseline ${label}: ${entry}`);
    }
  }
}

if (problems.size) {
  console.error([...problems].join('\n'));
  console.error('Fix new unused code and remove stale entries from scripts/lint/unused-code-baseline.json.');
  process.exitCode = 1;
} else {
  console.log(`Unused code baseline matches ${current.files.size} files and ${current.exports.size} exports.`);
}
