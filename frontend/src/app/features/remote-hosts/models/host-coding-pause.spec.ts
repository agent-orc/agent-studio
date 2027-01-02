import { describe, expect, it } from 'vitest';
import type { HostCodingPause } from '../../../models/task.model';
import { hostCodingPauseLabel, hostsPaused } from './host-coding-pause';
import type { RemoteHost } from './remote-host.model';

const PAUSE: HostCodingPause = {
  host: 'host-a', state: 'paused', reason: '3 different cards failed.', startedAt: '2026-12-27T11:20:00Z',
  endsAt: '2026-12-27T11:30:00Z', durationMinutes: 10, cards: [], testCard: null,
};
const at = (time: string) => Date.parse(`2026-12-27T${time}Z`);

describe('host coding pause', () => {
  it('counts down, then waits for one card, then names the card that tests the host', () => {
    expect(hostCodingPauseLabel(PAUSE, at('11:21:30'))).toBe('Paused for new coding work for 9 min');
    expect(hostCodingPauseLabel(PAUSE, at('11:30:00'))).toBe('Paused: gets one card next');
    expect(hostCodingPauseLabel({ ...PAUSE, state: 'awaits-card' }, at('11:29:00'))).toBe('Paused: gets one card next');
    expect(hostCodingPauseLabel({ ...PAUSE, state: 'tests-card', testCard: 'AGT-4' }, at('11:31:00')))
      .toBe('Testing one card: AGT-4');
  });

  it('lists paused live hosts, the longest-paused first', () => {
    const host = (name: string, startedAt: string | null, status = 'online') => ({
      name, status, codingPause: startedAt ? { ...PAUSE, startedAt } : null }) as RemoteHost;
    expect(hostsPaused([host('later', '2026-12-27T11:20:00Z'), host('open', null), host('first', '2026-12-27T11:10:00Z'),
      host('gone', '2026-12-27T11:00:00Z', 'retired')]).map(item => item.name)).toEqual(['first', 'later']);
  });
});
