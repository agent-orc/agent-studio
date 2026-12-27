import { spawn } from 'node:child_process';
import { mkdtemp, open, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { dirname, join, posix } from 'node:path';
import { fileURLToPath } from 'node:url';

const frontendRoot = dirname(dirname(fileURLToPath(import.meta.url)));

const mib = 1024 ** 2;
const gib = 1024 ** 3;
const cgroupRoot = '/sys/fs/cgroup';

async function effectiveMemoryLimit(read) {
  let membership;
  try {
    membership = await read('/proc/self/cgroup', 'utf8');
  } catch {
    return Infinity;
  }
  const cgroup = membership.split('\n').find(line => line.startsWith('0::/'));
  if (!cgroup) return Infinity;

  let directory = posix.join(cgroupRoot, cgroup.slice(3));
  let limit = Infinity;
  while (directory === cgroupRoot || directory.startsWith(cgroupRoot + '/')) {
    try {
      const value = (await read(posix.join(directory, 'memory.max'), 'utf8')).trim();
      if (/^\d+$/.test(value)) limit = Math.min(limit, Number(value));
    } catch {
      // An unavailable leaf does not rule out a limit on its parent.
    }
    if (directory === cgroupRoot) break;
    directory = posix.dirname(directory);
  }
  return limit;
}

/**
 * Node sizes the heap using the smaller of memory.max and memory.high. At a 16 GiB
 * memory.max with memory.high at 14.4 GiB, the default leaves about 2 GiB for
 * Angular's type-check worker, too little for the whole application. Allow up to
 * 40% of memory.max per isolate, capped at 4 GiB, unless the caller sets a heap size.
 */
export function heapArgs(limit, env) {
  if (!Number.isFinite(limit) || /--max-old-space-size\b/.test(env.NODE_OPTIONS ?? '')) return [];
  return [`--max-old-space-size=${Math.min(4096, Math.floor(limit * 0.4 / mib))}`];
}

export async function runAngular(args, reportPath, {
  read = readFile, spawnChild = spawn, env = process.env, writeLine = console.log,
} = {}) {
  const limit = await effectiveMemoryLimit(read);
  const memorySaving = limit < 12 * gib;
  const childEnv = { ...env, AGENT_STUDIO_VITEST_REPORT: reportPath };
  if (memorySaving) {
    childEnv.GOMEMLIMIT ??= '1GiB';
    childEnv.GOGC ??= '25';
  }
  writeLine(`Frontend unit tests: memory limit ${Number.isFinite(limit) ? `${limit} bytes` : 'none detected'}, mode ${memorySaving ? 'memory-saving' : 'standard'}`);
  return new Promise((resolve, reject) => {
    const child = spawnChild(process.execPath, [
      ...(memorySaving ? ['--optimize-for-size'] : []),
      ...heapArgs(limit, env),
      join(frontendRoot, 'node_modules/@angular/cli/bin/ng.js'),
      'test', 'frontend', '--watch=false', '--progress=false', ...args,
    ], {
      cwd: frontendRoot,
      env: childEnv,
      stdio: 'inherit',
      windowsHide: true,
    });
    child.once('error', reject);
    child.once('close', (code, signal) => resolve(signal ? 1 : code ?? 1));
  });
}

export function completedTestSummary(report) {
  const files = report?.testResults;
  if (!Array.isArray(files) || files.length === 0
      || !Number.isInteger(report.numTotalTests) || report.numTotalTests < 1
      || !Number.isInteger(report.numPassedTests) || report.numPassedTests < 1
      || report.numFailedTests > 0)
    return null;
  const passedFiles = files.filter(file => file?.status === 'passed').length;
  if (passedFiles === 0) return null;
  return `Test Files  ${passedFiles} passed (${files.length})\n`
    + `Tests  ${report.numPassedTests} passed (${report.numTotalTests})`;
}

export async function runUnitTests(args, run = runAngular, writeLine = console.log, retainedReportPath) {
  const reportDir = retainedReportPath ? null : await mkdtemp(join(tmpdir(), 'agent-studio-vitest-'));
  const reportPath = retainedReportPath || join(reportDir, 'report.json');
  if (retainedReportPath) await (await open(retainedReportPath, 'wx')).close();
  try {
    const code = await run(args, reportPath);
    if (code !== 0) return code;
    let report;
    try {
      report = JSON.parse(await readFile(reportPath, 'utf8'));
    } catch (error) {
      console.error(`Vitest completed without a readable report at ${reportPath}: ${error.message}`);
      return 2;
    }
    const summary = completedTestSummary(report);
    if (!summary) {
      console.error(`Vitest completed without test results in ${reportPath}`);
      return 2;
    }
    writeLine(summary);
    return 0;
  } finally {
    if (reportDir) await rm(reportDir, { recursive: true, force: true });
  }
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  process.exitCode = await runUnitTests(
    process.argv.slice(2), undefined, undefined, process.env.AGENT_STUDIO_GATE_VITEST_REPORT,
  );
}
