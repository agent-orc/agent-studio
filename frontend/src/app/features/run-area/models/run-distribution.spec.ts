import { describe, expect, it } from 'vitest';
import { formatHours, modeDescription, roundRows, windowRows, windowStateTone, type DistributionRound } from './run-distribution';

const ROUND: DistributionRound = {
  id: 'r-1', at: '2026-12-15T10:00:00Z', trigger: 'schedule', mode: 'shadow', status: 'skipped', chooser: 'rules',
  windows: [], refusedCandidates: [], chosenMoves: [], skipReason: 'single-provider', repeats: 3,
  decisionRecordId: null, applied: false,
};

describe('run distribution model (AGT-5248)', () => {
  it('takes the state of a window from the newest round that read it', () => {
    const outlook = [{ cliType: 'codex', subscriptionKey: null, windowLabel: 'Weekly', usedPct: 12, resetAt: null, hoursToReset: null,
      capPct: 100, codingCapPct: 90, unusedAtResetPoints: null, evidence: 'fresh' }];
    const newer = { ...ROUND, windows: [{ cliType: 'Codex', subscriptionKey: null, windowLabel: 'weekly', state: 'near-limit' }] };
    const older = { ...ROUND, windows: [{ cliType: 'codex', subscriptionKey: null, windowLabel: 'Weekly', state: 'normal' }] };
    expect(windowRows(outlook, [newer, older])[0].state).toBe('near-limit');
    expect(windowRows(outlook, [{ ...newer, windows: [{ ...newer.windows[0], subscriptionKey: 'other' }] }])[0].state).toBe('not-evaluated');
  });

  it('names a skipped round with its reason and repeats and allows undo only for an applied round', () => {
    const [skipped, applied, unfinished] = roundRows([ROUND, { ...ROUND, status: 'applied', applied: true },
      { ...ROUND, status: 'applying', applied: false }]);
    expect(skipped.detail).toBe('single-provider · repeated 3 times');
    expect(skipped.undoable).toBe(false);
    expect(applied.undoable).toBe(true);
    expect(unfinished.undoable).toBe(false);
  });

  it('formats hours, tones and modes', () => {
    expect(formatHours(null)).toBe('—');
    expect(formatHours(-1)).toBe('0 h');
    expect(formatHours(5.25)).toBe('5.3 h');
    expect(formatHours(31.6)).toBe('32 h');
    expect(windowStateTone('blocked')).toBe('danger');
    expect(windowStateTone('something-new')).toBe('neutral');
    expect(modeDescription('later')).toContain('treats it as off');
  });
});
