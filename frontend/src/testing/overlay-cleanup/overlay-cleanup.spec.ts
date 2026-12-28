import { spawn } from 'node:child_process';
import { describe, expect, it } from 'vitest';

/** Runs the leaving file and then the next file in one worker of a separate Vitest process. */
function runInOrder(cleanup: 'enabled' | 'disabled'): Promise<{ code: number | null; output: string }> {
  // The child must not take itself for a worker of this run.
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !name.startsWith('VITEST')));
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [
      'node_modules/vitest/vitest.mjs', 'run',
      '--config', 'src/testing/overlay-cleanup/ordered-run.vitest.mjs',
    ], {
      env: { ...env, NO_COLOR: '1', OVERLAY_CLEANUP_DISABLED: cleanup === 'disabled' ? '1' : '0' },
      windowsHide: true,
    });
    let output = '';
    child.stdout.on('data', chunk => output += chunk);
    child.stderr.on('data', chunk => output += chunk);
    child.once('error', reject);
    child.once('close', code => resolve({ code, output }));
  });
}

describe('Overlay cleanup between spec files', () => {
  it('removes a tooltip one file left before the next file starts and names the file', async () => {
    const { code, output } = await runInOrder('enabled');

    expect(code, output).toBe(0);
    expect(output).toContain('2 passed (2)');
    const lines = output.match(/\[overlay-cleanup\].*/g);
    expect(lines).toHaveLength(1);
    expect(lines?.[0]).toMatch(/\/overlay-leftover\.spec\.ts: removed 1 leftover tooltip element\(s\)$/);
  }, 60_000);

  it('would reach the next file without the cleanup', async () => {
    const { code, output } = await runInOrder('disabled');

    expect(code, output).toBe(1);
    expect(output).toContain('expected 1 to be +0');
  }, 60_000);
});
