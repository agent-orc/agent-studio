import { spawn, execFileSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { once } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import { fileURLToPath } from 'node:url';

const check = 'tools-contract';
const tools = 'tools/studio-op';
const root = fileURLToPath(new URL('../..', import.meta.url));
const frontend = path.join(root, 'frontend');
const reporter = new URL('./tools-contract-reporter.mjs', import.meta.url).href;
const files = [
  'tools/studio-op/test/batches.test.mjs',
  'tools/studio-op/test/renewal.test.mjs',
  'tools/studio-op/test/device-key.test.mjs',
  'tools/studio-op/test/agent.test.mjs',
  'tools/studio-op/test/accept-policy.test.mjs',
  'tools/studio-op/test/credential.test.mjs',
  'tools/studio-op/test/working-set.test.mjs',
  'tools/studio-op/test/routing.test.mjs',
  'tools/studio-op/test/roles.test.mjs',
  'tools/studio-op/test/team-members.test.mjs',
  'tools/studio-op/test/json-output.test.mjs',
  'tools/studio-op/test/queue.test.mjs',
  'tools/studio-op/test/hosts.test.mjs',
  'tools/studio-op/test/card-ops.test.mjs',
  'tools/studio-op/test/doc.test.mjs',
  'tools/studio-op/test/goals.test.mjs',
  'tools/studio-op/test/watch-policy.test.mjs',
  'tools/studio-op/test/cli.test.mjs',
  'tools/studio-op/test/login.test.mjs',
  'tools/studio-op/test/qr.test.mjs',
  'tools/studio-op/test/studio.test.mjs',
  'tools/studio-op/test/profiles.test.mjs',
];
// Node applies this limit to each file as well as its individual tests.
// Allow the sequential CLI cases and the 120-second JSON contract to finish.
const options = ['--test', '--test-concurrency=1', '--test-timeout=120000'];
const testPaths = files.map(file => '../' + file);
const command = ['node', ...options, ...testPaths];
const cache = process.env.STUDIO_OP_RECEIPT_DIR && path.resolve(process.env.STUDIO_OP_RECEIPT_DIR);
const artifacts = process.env.AGENTSTUDIO_GATE_ARTIFACT_DIR || process.env.JOB_RESULTS_DIR;
const artifactPath = artifacts && path.join(artifacts, check + '.json');
const environment = Object.fromEntries(Object.entries(process.env)
  .filter(([name]) => /^(PATH|HOME|USERPROFILE|TMPDIR|TEMP|TMP|XDG_RUNTIME_DIR|SYSTEMROOT|WINDIR|COMSPEC|PATHEXT|LANG|LC_\w+|TZ)$/i.test(name))
  .sort(([left], [right]) => left.localeCompare(right)));
const hash = value => createHash('sha256').update(value).digest('hex');
const platformSkips = process.platform === 'win32' ? {
  'credential.test.mjs': ['refuses a file readable by group or others', 'refuses a symbolic link'],
  'renewal.test.mjs': [
    'resident binds and cleans up with a 120-byte temp directory',
    'resident releases its directory and propagates a failed bind',
    'socket directory choice budgets the complete UTF-8 path',
  ],
} : {
  'credential.test.mjs': ['Windows ACL inspection accepts a private file and detects extra read grants'],
};

function inputDigest() {
  const sources = fs.readdirSync(path.join(root, tools), { recursive: true, withFileTypes: true })
    .filter(entry => !entry.isDirectory())
    .map(entry => path.relative(root, path.join(entry.parentPath, entry.name)).split(path.sep).join('/'));
  sources.push('.nvmrc', 'frontend/package.json', 'frontend/package-lock.json',
    'contracts/TaskServer.Contracts/TaskStates.cs',
    // profiles.test.mjs reads the checked-in AGT-DEV and AGT-PROD profiles (AGT-5031).
    'deploy/identities/studio-op/agt-dev.studio-op.json', 'deploy/identities/studio-op/agt-prod.studio-op.json');
  return hash(JSON.stringify(sources.sort().map(file => [file, hash(fs.readFileSync(path.join(root, file)))])));
}

function candidate() {
  return execFileSync('git', ['rev-parse', '--verify', 'HEAD'], {
    cwd: root,
    encoding: 'utf8',
    windowsHide: true,
  }).trim();
}

function complete(receipt) {
  if (receipt?.status !== 'passed' || receipt.exitCode !== 0 || receipt.signal !== null
      || !Array.isArray(receipt.cases) || !Array.isArray(receipt.fileSummaries)) return false;
  const green = (summary, cases) => {
    const skipped = cases.filter(item => item.skip).length;
    return summary?.success === true && cases.length > skipped && summary.counts?.tests === cases.length
      && summary.counts.skipped === skipped && summary.counts.passed === cases.length - skipped
      && ['failed', 'cancelled', 'todo'].every(name => summary.counts[name] === 0);
  };
  return receipt.fileSummaries.length === files.length
    && receipt.casesDigest === hash(JSON.stringify(receipt.cases))
    && receipt.cases.every(item => item && typeof item.name === 'string' && files.includes(item.file)
      && (item.passed === true && !item.skip || item.passed === false && typeof item.skip === 'string' && item.skip
        && platformSkips[path.basename(item.file)]?.includes(item.name)))
    && green(receipt.summary, receipt.cases)
    && files.every(file => {
      const summaries = receipt.fileSummaries.filter(item => item?.file === file);
      return summaries.length === 1 && green(summaries[0], receipt.cases.filter(item => item.file === file));
    });
}

function writeReceipt(destination, receipt) {
  fs.mkdirSync(path.dirname(destination), { recursive: true, mode: 0o700 });
  const temporary = destination + '.' + randomUUID() + '.tmp';
  try {
    fs.writeFileSync(temporary, JSON.stringify(receipt, null, 2) + '\n', { flag: 'wx', mode: 0o600 });
    fs.renameSync(temporary, destination);
  } finally {
    fs.rmSync(temporary, { force: true });
  }
}

function collect(eventsPath) {
  const cases = [];
  const fileSummaries = [];
  const summaries = [];
  let malformed = false;
  if (fs.existsSync(eventsPath)) {
    for (const line of fs.readFileSync(eventsPath, 'utf8').trim().split('\n').filter(Boolean)) {
      let event;
      try { event = JSON.parse(line); }
      catch (error) {
        if (!(error instanceof SyntaxError)) throw error;
        malformed = true;
        break;
      }
      const { type, file, ...data } = event;
      const relative = file && path.relative(root, file).split(path.sep).join('/');
      if (type !== 'test:summary') cases.push({ ...data, file: relative });
      else if (file) fileSummaries.push({ ...data, file: relative });
      else summaries.push(data);
    }
  }
  return {
    cases, casesDigest: hash(JSON.stringify(cases)), fileSummaries,
    summary: !malformed && summaries.length === 1 ? summaries[0] : null,
  };
}

async function run(identity, expectedSha) {
  const temporary = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-contract-'));
  const eventsPath = path.join(temporary, 'events.jsonl');
  const start = performance.now();
  try {
    const child = spawn(process.execPath, [...options,
      '--test-reporter=tap', '--test-reporter=' + reporter,
      '--test-reporter-destination=stdout', '--test-reporter-destination=' + eventsPath, ...testPaths],
    {
      cwd: frontend,
      env: { ...environment, ...(process.env.JOB_RESULTS_DIR && { JOB_RESULTS_DIR: process.env.JOB_RESULTS_DIR }) },
      stdio: ['ignore', 'inherit', 'inherit'],
      windowsHide: true,
    });
    let interrupted;
    const handlers = new Map(['SIGINT', 'SIGTERM'].map(signal => [signal, () => {
      interrupted = signal;
      child.kill(signal);
    }]));
    for (const [signal, handler] of handlers) process.on(signal, handler);
    try {
      const [exitCode, childSignal] = await once(child, 'close');
      const signal = interrupted ?? childSignal;
      const receipt = {
        identity, status: 'passed', exitCode, signal,
        durationMs: Math.round(performance.now() - start),
        ...collect(eventsPath),
      };
      if (signal) receipt.status = 'incomplete';
      else if (exitCode !== 0) receipt.status = 'failed';
      else if (!complete(receipt) || inputDigest() !== identity.inputs || candidate() !== expectedSha)
        receipt.status = 'incomplete';
      return receipt;
    } finally {
      for (const [signal, handler] of handlers) process.off(signal, handler);
    }
  } finally {
    fs.rmSync(temporary, { recursive: true, force: true });
  }
}

async function main() {
  if (artifactPath) fs.rmSync(artifactPath, { force: true });
  const sha = candidate();
  const identity = {
    version: 1, check, sha, command, inputs: inputDigest(),
    toolchain: {
      node: process.version, versions: process.versions, executable: hash(fs.readFileSync(process.execPath)),
      platform: process.platform, arch: process.arch, release: os.release(),
      startup: hash(JSON.stringify([process.execArgv, process.env.NODE_OPTIONS])),
    },
    environment: hash(JSON.stringify(environment)),
  };
  // Linux has no platform-native key provider in this suite. On other platforms
  // a fresh run also exercises the installed native key tooling.
  const key = hash(JSON.stringify(identity));
  const cachedPath = cache && process.platform === 'linux' ? path.join(cache, key + '.json') : null;
  let receipt;
  if (cachedPath) {
    try {
      const previous = JSON.parse(fs.readFileSync(cachedPath, 'utf8'));
      if (JSON.stringify(previous?.identity) === JSON.stringify(identity) && complete(previous)) receipt = previous;
    } catch (error) {
      if (!(error instanceof SyntaxError) && !['ENOENT', 'EACCES', 'ENOTDIR', 'EISDIR', 'EPERM'].includes(error.code))
        throw error;
    }
  }
  const reused = Boolean(receipt);
  receipt ??= await run(identity, sha);
  if (!reused && cachedPath && receipt.status === 'passed') writeReceipt(cachedPath, receipt);
  if (artifactPath) writeReceipt(artifactPath, { ...receipt, reused });
  console.log(`[${check}] ${receipt.status} sha=${sha} key=${key} cases=${receipt.cases.length} durationMs=${receipt.durationMs} source=${reused ? 'receipt' : 'fresh'}`);
  if (receipt.status !== 'passed') {
    console.error(`[${check}] exit=${receipt.exitCode} signal=${receipt.signal ?? 'none'}`);
    process.exitCode = receipt.signal ? 128 + (os.constants.signals[receipt.signal] ?? 0) : receipt.exitCode || 1;
  }
}

main().catch(error => {
  console.error(`[${check}] incomplete: ${error.message}`);
  process.exitCode = 1;
});
