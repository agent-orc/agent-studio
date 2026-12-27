import { describe, expect, it } from 'vitest';
import { projectRunnerMode } from './studio-shell.auto-pickup';

describe('projectRunnerMode', () => {
  it('uses project pickup settings when a remote project has no local runner', () => {
    const modes = { 'remote-auto': 'auto', 'remote-manual': 'manual', 'remote-paused': 'paused' } as const;
    expect(projectRunnerMode('remote-auto', modes, {})).toBe('auto-continuous');
    expect(projectRunnerMode('remote-manual', modes, {})).toBe('manual');
    expect(projectRunnerMode('remote-paused', modes, {})).toBe('paused');
  });

  it('falls back to the local runner status while settings load, then to manual', () => {
    expect(projectRunnerMode('alpha', {}, { alpha: { mode: 'auto-continuous' } })).toBe('auto-continuous');
    expect(projectRunnerMode('beta', {}, {})).toBe('manual');
  });
});
