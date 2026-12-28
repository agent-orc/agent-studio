import { describe, expect, it } from 'vitest';
import {
  clockText, dayTime, episodeLead, episodeSize, episodeTitle, latestUpdate, lengthText, nextSpoken, readEpisodeList, soundState, speakerName,
  type EpisodeChapter, type EpisodeSummary,
} from './listen';

const EPISODE: EpisodeSummary = {
  id: '2026-12-27-update', kind: 'update', date: '2026-12-27', writtenAt: '2026-12-27T06:45:00Z', seconds: 102, questions: 1,
  chapters: ['situation', 'news', 'question', 'running'], speakers: [], sound: 'ready',
};
const DECISIONS: EpisodeSummary = { ...EPISODE, id: '2026-12-27-decisions', kind: 'decisions', questions: 5, chapters: ['question'] };

describe('listen texts', () => {
  it('names an episode by its day or by its questions', () => {
    expect(episodeTitle(EPISODE)).toBe('Your update for Sunday');
    expect(episodeTitle(DECISIONS)).toBe('Five decisions to listen to');
    expect(episodeTitle({ ...DECISIONS, questions: 1 })).toBe('One decision to listen to');
  });

  it('promises only the chapters the episode has', () => {
    expect(episodeLead(EPISODE)).toBe('What happened, one question and what runs without you.');
    expect(episodeLead({ ...EPISODE, questions: 0, chapters: ['situation', 'running'] })).toBe('How things are and what runs without you.');
    expect(episodeLead(DECISIONS)).toBe('Each question with its choices. Answer with a tap or later.');
  });

  it('gives a measured length, or says why there is none', () => {
    const size = (episode: EpisodeSummary) => episodeSize(episode).replaceAll('\u00a0', ' ');
    expect(size(EPISODE)).toBe('2 min · 1 question');
    expect(size({ ...EPISODE, seconds: null, sound: 'off', questions: 0 })).toBe('Text only · No question');
    expect(size({ ...EPISODE, seconds: null, sound: 'preparing' })).toBe('Sound is on its way · 1 question');
    expect([lengthText(12), lengthText(54), lengthText(55), lengthText(150)]).toEqual(['12 sec', '54 sec', '1 min', '3 min']);
    expect([clockText(0), clockText(22.6), clockText(61)]).toEqual(['0:00', '0:23', '1:01']);
  });

  it('explains missing sound, and says nothing when all is there', () => {
    expect(soundState(EPISODE)).toBeNull();
    expect(soundState({ ...EPISODE, seconds: null, sound: 'limit' })).toMatchObject({ tone: 'warning', label: 'Monthly limit reached' });
    expect(soundState({ ...EPISODE, seconds: null, sound: 'no-key' })!.text).toContain('no key');
    // One chapter of an older day has no sound.
    expect(soundState({ ...EPISODE, seconds: null })!.label).toBe('Not all with sound');
  });

  it('names the role while nobody holds it', () => {
    expect(speakerName({ role: 'chief-of-staff', name: 'Noa' })).toBe('Noa');
    expect(speakerName({ role: 'chief-of-staff', name: null })).toBe('Chief of staff');
    expect(speakerName({ role: 'unknown', name: null })).toBe('The team');
  });
});

describe('listen times', () => {
  it('writes the day in words', () => {
    const now = new Date(2026, 11, 28, 9, 0);
    const text = (day: number) => dayTime(new Date(2026, 11, day, 6, 45).toISOString(), now);
    expect([text(28), text(27), text(29), text(24)]).toEqual(['Today, 06:45', 'Yesterday, 06:45', 'Tomorrow, 06:45', 'Thursday, 06:45']);
  });

  it('offers the update of the last 24 hours on Today, never the decisions', () => {
    const list = { episodes: [DECISIONS, EPISODE], next: '2026-12-28T06:45:00Z' };
    expect(latestUpdate(list, Date.parse('2026-12-28T06:44:00Z'))?.id).toBe(EPISODE.id);
    expect(latestUpdate(list, Date.parse('2026-12-28T06:45:00Z'))).toBeNull();
    expect(latestUpdate(null, 0)).toBeNull();
  });
});

it('skips chapters without sound', () => {
  const chapters = [null, '/a', null, '/b', null].map(soundUrl => ({ soundUrl }) as EpisodeChapter);
  expect([0, 2, 4].map(start => nextSpoken(chapters, start))).toEqual([1, 3, null]);
});

it('does not take another answer for a list', () => {
  expect(readEpisodeList([])).toBeNull();
  expect(readEpisodeList(null)).toBeNull();
  expect(readEpisodeList({ episodes: [], next: '2026-12-28T06:45:00Z' })).not.toBeNull();
});
