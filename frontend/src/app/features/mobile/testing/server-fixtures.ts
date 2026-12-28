import type { ServerBrief, ServersBrief } from '../models/server-brief';

/** Invented servers for the phone pages of AGT-5591, in the wire form of `GET /api/operator/servers/brief`. */
const LAST_DAY = Date.parse('2026-12-27');

/** Fourteen days that end on 27 December; the last value is the newest. */
function days(processor: readonly number[], memory: number, disk: readonly number[]): ServerBrief['history'] {
  return disk.map((value, index) => ({
    day: new Date(LAST_DAY - (disk.length - 1 - index) * 86_400_000).toISOString().slice(0, 10),
    processor: processor[index % processor.length], memory: memory + index % 3, disk: value,
  }));
}

export const STUDIO_SERVER: ServerBrief = {
  id: 'studio', name: 'Studio server', job: 'The studio', state: 'ok', sentence: 'At this pace the disk is 90 percent full in five weeks.',
  processor: 34, memory: 61, disk: 71, readingAt: '2026-12-27T08:58:00Z', running: 0, freePlaces: null, hold: null,
  forecast: 'At this pace the disk is 90 percent full in five weeks.', backup: { lastGoodAt: '2026-12-27T02:10:00Z' }, cards: [],
  history: days([28, 31, 45, 38, 30, 33, 34], 59, [64, 64.6, 65.1, 65.5, 66.2, 66.8, 67.1, 67.9, 68.3, 68.9, 69.4, 70, 70.5, 71]),
};
export const CODING_SERVER: ServerBrief = {
  id: 'coding', name: 'Workshop', job: 'Coding work of the agents and checks of finished work', state: 'ok',
  sentence: 'Six cards run here. There is room for four more.',
  processor: 82, memory: 58, disk: 47, readingAt: '2026-12-27T08:59:00Z', running: 6, freePlaces: 4, hold: null, forecast: null, backup: null,
  cards: ['See every server on the phone', 'Find a document by its title', 'Send a message when a backup fails'].map((title, index) =>
    ({ key: `FIX-${index + 1}`, title, project: index === 1 ? 'Learning site' : 'Agent Studio' })),
  history: days([60, 72, 81, 77, 64, 79, 82], 55, [48, 47, 48, 46, 47, 47]),
};
export const TEST_SERVER: ServerBrief = {
  id: 'server-1a2b3c4d5e', name: 'Test server', job: 'Tests of new versions', state: 'ok', sentence: 'Nothing needs a look here.',
  processor: null, memory: null, disk: 38, readingAt: '2026-12-27T08:59:00Z', running: null, freePlaces: 2, hold: null, forecast: null, backup: null,
  cards: [], history: [{ day: '2026-12-27', processor: null, memory: null, disk: 38 }],
};
/** The disk is fine, but the last good backup is five days old. */
export const NO_BACKUP: ServerBrief = {
  ...STUDIO_SERVER, state: 'warning', sentence: 'No backup since 22 December.', backup: { lastGoodAt: '2026-12-22T02:10:00Z' },
};
/** Reports, but sends no numbers. */
export const UNMEASURED: ServerBrief = {
  id: 'old', name: 'Old server', job: 'Coding work of the agents', state: 'none', sentence: 'Nobody measures this server yet.',
  processor: null, memory: null, disk: null, readingAt: null, running: 0, freePlaces: null, hold: null, forecast: null, backup: null, cards: [], history: [],
};
/** Stopped three hours ago with an almost full disk. */
export const SILENT: ServerBrief = {
  ...CODING_SERVER, id: 'silent', name: 'Second workshop', state: 'warning', sentence: 'It has not reported for three hours.', disk: 93,
  readingAt: '2026-12-27T05:58:00Z', running: 0, freePlaces: null, cards: [],
};

export function serversOf(servers: readonly ServerBrief[], extra: Partial<ServersBrief> = {}): ServersBrief {
  return { at: '2026-12-27T09:00:00Z', servers, ...extra };
}
