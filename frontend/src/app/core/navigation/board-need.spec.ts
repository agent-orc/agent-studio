import { describe, expect, it } from 'vitest';
import { pageShowsCards } from './board-need';
import { parseStudioRoute } from './studio-route';

describe('pageShowsCards', () => {
  it.each([
    '#/workspace/team', '#/decisions/needs', '#/feed', '#/workspace/settings/access',
    '#/projects/demo/settings', '#/projects/demo/settings/general', '#/projects/demo/git',
  ])('%s gets the small board', address => {
    const route = parseStudioRoute(address);
    expect(route).not.toBeNull();
    expect(pageShowsCards(route)).toBe(false);
  });

  it.each(['#/overview', '#/board', '#/projects/demo'])('%s gets the cards', address =>
    expect(pageShowsCards(parseStudioRoute(address))).toBe(true));

  it('gives the cards to no address, a card, and a page it does not know', () => {
    expect([null, { kind: 'task' }, { kind: 'goal' }, { kind: 'new-page' }, { kind: 'welcome', page: null },
      { kind: 'hub', section: 'settings-like' }].map(pageShowsCards)).toEqual([true, true, true, true, true, true]);
  });
});
