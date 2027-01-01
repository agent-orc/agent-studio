import { describe, expect, it } from 'vitest';
import { CODING_SERVER, NO_BACKUP, SILENT, STUDIO_SERVER, TEST_SERVER, UNMEASURED } from '../testing/server-fixtures';
import { backupText, placesText, readServersBrief, readingText, serverLines, serverLoads, serversLead, serversTile } from './server-brief';

const NOW = new Date(2026, 11, 27, 9);

describe('server-brief', () => {
  it('refuses an answer that is no brief', () => {
    expect(readServersBrief([])).toBeNull();
    expect(readServersBrief({ servers: [] })).toBeNull();
    expect(readServersBrief({ at: '2026-12-27T09:00:00Z', servers: [] })).not.toBeNull();
  });

  it('says in one sentence how many servers need a look', () => {
    expect(serversLead([])).toBeNull();
    expect(serversLead([STUDIO_SERVER, CODING_SERVER])).toBe('All two servers are fine.');
    expect(serversLead([NO_BACKUP, STUDIO_SERVER, CODING_SERVER, TEST_SERVER])).toBe('One of four servers needs a look.');
    expect(serversLead([NO_BACKUP, SILENT, CODING_SERVER])).toBe('Two of three servers need a look.');
    expect(serversLead([NO_BACKUP, SILENT])).toBe('All two servers need a look.');
    expect(serversLead([CODING_SERVER, UNMEASURED])).toBe('No server needs a look. One of two is not measured.');
    expect([CODING_SERVER, NO_BACKUP, UNMEASURED].map(server => serversLead([server])))
      .toEqual(['The server is fine.', 'The server needs a look.', 'Nobody measures the server yet.']);
  });

  it('gives Today one number, and never counts an unmeasured server as fine', () => {
    expect(serversTile([])).toBeNull();
    expect(serversTile([NO_BACKUP, CODING_SERVER])).toEqual({ value: '1 of 2', text: 'needs a look' });
    expect(serversTile([UNMEASURED, CODING_SERVER])).toEqual({ value: '1 of 2', text: 'is fine' });
    expect(serversTile([STUDIO_SERVER, CODING_SERVER])).toEqual({ value: '2 of 2', text: 'are fine' });
  });

  it('marks only a full disk; a busy processor is no reason for a look', () => {
    expect(serverLoads({ ...CODING_SERVER, processor: 99 }).some(load => load.high)).toBe(false);
    expect(serverLoads(SILENT).map(load => load.high)).toEqual([false, false, true]);
    expect(serverLoads(TEST_SERVER).map(load => load.percent)).toEqual([null, null, 38]);
  });

  it('draws every stored day and leaves a gap for a missing one', () => {
    const [processor, , disk] = serverLines({ ...STUDIO_SERVER, history: [
      { day: '2026-12-24', processor: 20, memory: 50, disk: 60 }, { day: '2026-12-27', processor: null, memory: 52, disk: 62 }] });
    expect(processor.series).toEqual([20, null, null, null]);
    expect(disk.series).toEqual([60, null, null, 62]);
    expect(disk.labels).toEqual(['24 Dec', '25 Dec', '26 Dec', '27 Dec']);
    expect(disk.text).toBe('The last value of each day.');
    expect(processor.text).toBe('The average of each day. The last reading was 34 %.');
    expect(serverLines(UNMEASURED)[0]).toMatchObject({ series: [], text: 'Nobody measures this here.', measured: false });
    expect(serverLines({ ...STUDIO_SERVER, history: [] })[2]).toMatchObject({
      measured: true, text: 'The last reading was 71 %. The first day is still to come.' });
  });

  it('names the reading, the backup and the free places, and what nobody knows', () => {
    const at = new Date(2026, 11, 27, 2, 10).toISOString();
    expect(readingText({ ...STUDIO_SERVER, readingAt: at }, NOW)).toBe('Last reading: today, 02:10');
    expect(readingText(UNMEASURED, NOW)).toBe('There is no reading yet.');
    expect(backupText({ ...STUDIO_SERVER, backup: { lastGoodAt: at } }, NOW)).toBe('Today, 02:10');
    expect(backupText({ ...STUDIO_SERVER, backup: { lastGoodAt: null } }, NOW)).toBe('No good backup yet');
    expect(backupText({ ...STUDIO_SERVER, backup: { lastGoodAt: null, unread: true } }, NOW)).toBe('Not available right now');
    expect(backupText(CODING_SERVER, NOW)).toContain('Not needed');
    expect(placesText(CODING_SERVER)).toBe('There is room for four more.');
    expect(placesText({ ...CODING_SERVER, running: 0, freePlaces: 2 })).toBe('There is room for two.');
    expect(placesText({ ...CODING_SERVER, freePlaces: 0 })).toBe('There is no room for more.');
    expect(placesText({ ...CODING_SERVER, freePlaces: 0, hold: 'It takes no new work: it is too busy.' })).toBeNull();
    expect(placesText(STUDIO_SERVER)).toBeNull();
  });
});
