// Proposed replacement for frontend/scripts/build-studio.mjs (AGT-4718, Steering frontend pilot, card 2).
// Not live: a separately authorized maintainer copies it over the current file through an ordinary
// reviewed card. See README.md in this folder for the brief, cohorts and guardrails.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const frontend = path.join(root, 'frontend');
let sha = null;
try {
  const head = execFileSync('git', ['rev-parse', 'HEAD'], {
    cwd: root, encoding: 'utf8', windowsHide: true,
  }).trim();
  if (/^[0-9a-f]{40}$/.test(head)) sha = head;
} catch (error) {
  console.warn('Build commit identity unavailable:', error.message);
}

// esbuild reports these when its service process ended under a running build, for example after
// the kernel killed it. Angular can then wait until the gate-run budget ends, so the build stops
// on this affirmative signal instead. Compiler errors and successful builds never print it.
const serviceDeath = /The service (?:was stopped|is no longer running)/;
const serviceDeathExitCode = 70;
const serviceDeathGraceMs = 5000;

const cli = path.join(frontend, 'node_modules', '@angular', 'cli', 'bin', 'ng.js');
const groupKill = process.platform !== 'win32';
const child = spawn(process.execPath, [cli, 'build', 'frontend',
  '--define', `STUDIO_BUILD_SHA=${JSON.stringify(sha)}`, ...process.argv.slice(2)], {
  cwd: frontend,
  stdio: ['inherit', 'pipe', 'pipe'],
  env: process.stdout.isTTY && process.env.FORCE_COLOR === undefined ? { ...process.env, FORCE_COLOR: '1' } : process.env,
  detached: groupKill,
  windowsHide: true,
});

let signal = null;
let stopTimer = null;
watch(child.stdout, process.stdout);
watch(child.stderr, process.stderr);
for (const name of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
  process.on(name, () => {
    stop(name);
    process.exit(128 + (name === 'SIGINT' ? 2 : name === 'SIGTERM' ? 15 : 1));
  });
}

child.on('error', (error) => {
  throw error;
});
child.on('exit', () => {
  clearTimeout(stopTimer);
  if (signal !== null) stop('SIGKILL', true);
  // A descendant that still holds the output pipes must not keep the build open.
  setTimeout(() => {
    child.stdout.destroy();
    child.stderr.destroy();
  }, 2000).unref();
});
child.on('close', (code) => {
  clearTimeout(stopTimer);
  if (signal === null) {
    process.exitCode = code ?? 1;
    return;
  }
  process.stderr.write(`esbuild-service-death: ${signal.line}; build ended ${Date.now() - signal.at} ms after ` +
    `the signal (build exit ${code ?? 'none'}); exit ${serviceDeathExitCode}\n`);
  process.exitCode = serviceDeathExitCode;
});

// Output passes through unchanged; only complete lines are matched.
function watch(source, target) {
  let partial = '';
  source.setEncoding('utf8');
  source.on('data', (chunk) => {
    target.write(chunk);
    const lines = (partial + chunk).split('\n');
    partial = lines.pop().slice(-4096);
    for (const line of lines) inspect(line);
  });
  source.on('end', () => inspect(partial));
}

function inspect(line) {
  if (signal !== null || !serviceDeath.test(line)) return;
  signal = { line: line.replace(/\u001b\[[0-9;]*m/g, '').trim(), at: Date.now() };
  stopTimer = setTimeout(() => stop('SIGKILL'), serviceDeathGraceMs);
}

// After the build process exited, only the rest of its process group is stopped.
function stop(name, afterExit = false) {
  if (!afterExit && (child.exitCode !== null || child.signalCode !== null)) return;
  try {
    if (groupKill) process.kill(-child.pid, name);
    else if (!afterExit) spawnSync('taskkill', ['/T', '/F', '/PID', String(child.pid)], { stdio: 'ignore', windowsHide: true });
  } catch (error) {
    if (error.code !== 'ESRCH') throw error;
  }
}
