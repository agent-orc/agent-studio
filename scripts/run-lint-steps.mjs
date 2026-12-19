import { spawn } from 'node:child_process';
import { performance } from 'node:perf_hooks';

function runStep({ name, args }, cwd) {
  const started = performance.now();

  return new Promise((resolve) => {
    const child = spawn(process.execPath, args, {
      cwd,
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
    });
    const output = [];
    child.stdout.on('data', (chunk) => output.push(chunk));
    child.stderr.on('data', (chunk) => output.push(chunk));

    let launchError;
    child.on('error', (error) => { launchError = error; });
    child.on('close', (code, signal) => {
      const elapsed = ((performance.now() - started) / 1000).toFixed(2);
      const passed = !launchError && code === 0;
      const outcome = passed ? 'passed' : `failed (${launchError?.message ?? signal ?? code})`;
      console.log(`\n[${name}] ${outcome} in ${elapsed}s`);
      process.stdout.write(Buffer.concat(output));
      resolve(passed);
    });
  });
}

export async function runLintSteps(steps, cwd) {
  const results = await Promise.all(steps.map((step) => runStep(step, cwd)));
  if (results.includes(false)) process.exitCode = 1;
}
