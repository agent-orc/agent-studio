import { describe, expect, it } from 'vitest';
import { fixtureMilestoneList, fixtureMilestones } from '../testing/milestone-fixtures';
import {
  apiFilter, areaBars, autonomyLabel, chaptersOf, dayTitle, decidedByLabel, decisionHref, formatCost, formatTokens, liveRoute,
  mergeMilestoneLists, milestoneTime, modelsLabel, newestFirst, statePresentation, usageLabel,
} from './milestone';

describe('Progress & Story milestone helpers (AGT-5026)', () => {
  it('maps every digest filter to the API filter', () => {
    expect(apiFilter('all')).toBeNull();
    expect(apiFilter('autonomous')).toBe('autonomous');
    expect(apiFilter('ui')).toBe('ui');
    expect(apiFilter('ops')).toBe('ops');
    expect(apiFilter('unread')).toBe('unread');
  });

  it('places each milestone in the chapter of its UTC day, chapters and milestones newest first', () => {
    const list = fixtureMilestoneList(fixtureMilestones());
    list.milestones.reverse();
    const chapters = chaptersOf(list);
    expect(chapters.map(chapter => chapter.day.date)).toEqual(['2026-12-13', '2026-12-12', '2026-12-10']);
    expect(chapters.map(chapter => chapter.milestones.map(milestone => milestone.id))).toEqual([['MS-4', 'MS-3'], ['MS-2'], ['MS-1']]);
    expect(chapters.map(chapter => chapter.day.milestoneCount)).toEqual(chapters.map(chapter => chapter.milestones.length));
  });

  it('uses the UTC date, not the local one, for a milestone close to midnight', () => {
    const [milestone] = fixtureMilestones();
    const late = { ...milestone, createdAt: '2026-12-13T23:59:00Z' };
    const list = { ...fixtureMilestoneList([late]), milestones: [late] };
    expect(chaptersOf(list).map(chapter => chapter.day.date)).toEqual(['2026-12-13']);
  });

  it('drops a day the API listed without a listed milestone instead of showing an empty chapter', () => {
    const list = fixtureMilestoneList(fixtureMilestones(), 'ui');
    const withExtra = { ...list, days: [...list.days, { ...list.days[0], date: '2026-12-01' }] };
    expect(chaptersOf(withExtra).map(chapter => chapter.day.date)).toEqual(['2026-12-13']);
  });

  it('sorts newest first, and by number for the same time', () => {
    const [a, b] = fixtureMilestones();
    const same = [{ ...a, id: 'MS-9', createdAt: b.createdAt }, { ...b, id: 'MS-10' }];
    expect(newestFirst(same).map(milestone => milestone.id)).toEqual(['MS-10', 'MS-9']);
  });

  it('titles a day relative to now', () => {
    const now = Date.parse('2026-12-13T22:00:00Z');
    expect(dayTitle('2026-12-13', now)).toBe('Today · Sunday, 13 Dec 2026');
    expect(dayTitle('2026-12-12', now)).toBe('Yesterday · Saturday, 12 Dec 2026');
    expect(dayTitle('2026-12-10', now)).toBe('Thursday, 10 Dec 2026');
    expect(milestoneTime('2026-12-13T21:20:00Z')).toBe('13 Dec · 21:20 UTC');
  });

  it('formats tokens, cost and models', () => {
    expect(formatTokens(812_000)).toBe('812k tok');
    expect(formatTokens(1_250_000)).toBe('1.3M tok');
    expect(formatTokens(2_000_000)).toBe('2M tok');
    expect(formatTokens(640)).toBe('640 tok');
    expect(formatCost(5.481)).toBe('$5.48');
    expect(formatCost(1, false)).toBe('≥ $1.00');
    expect(usageLabel({ tokens: 346_000, cost: 2.38, allPriced: true })).toBe('346k tok · $2.38');
    expect(modelsLabel([{ model: 'a', tokens: 1, cost: 0 }, { model: 'b', tokens: 1, cost: 0 }])).toBe('2 models: a, b');
    expect(modelsLabel([])).toBe('no model usage');
  });

  it('shows the autonomy share as a percentage and says when no decision counts', () => {
    expect(autonomyLabel(0.8571)).toBe('86%');
    expect(autonomyLabel(null)).toBe('No decisions yet');
  });

  it('scales the area bars to the largest area', () => {
    const bars = areaBars([
      { area: 'a', filesChanged: 1, linesAdded: 300, linesRemoved: 100 },
      { area: 'b', filesChanged: 1, linesAdded: 100, linesRemoved: 0 },
    ]);
    expect(bars.map(bar => [bar.addedPercent, bar.removedPercent])).toEqual([[75, 25], [25, 0]]);
    expect(areaBars([])).toEqual([]);
  });

  it('names states and deciders, and links decisions to their records', () => {
    expect(statePresentation('proposed')).toEqual({ label: 'Proposed', tone: 'warning' });
    expect(statePresentation('confirmed')).toEqual({ label: 'Confirmed', tone: 'success' });
    expect(statePresentation('unknown')).toEqual({ label: 'unknown', tone: 'neutral' });
    expect(decidedByLabel({ decidedBy: 'Chief of staff', decidedByKind: 'team-member' })).toBe('Chief of staff (team member)');
    expect(decidedByLabel({ decidedBy: null, decidedByKind: null })).toBeNull();
    expect(decisionHref('DEC-DEMO-58')).toBe('#/decisions/DEC-DEMO-58');
  });

  it('lets the live frame load only a Studio hash route', () => {
    expect(liveRoute('#/board')).toBe('#/board');
    expect(liveRoute(' #/projects/demo-app/wiki ')).toBe('#/projects/demo-app/wiki');
    expect(liveRoute(null)).toBeNull();
    expect(liveRoute('https://example.com/#/board')).toBeNull();
    expect(liveRoute('javascript:alert(1)')).toBeNull();
    expect(liveRoute('#/board" onload="x')).toBeNull();
    expect(liveRoute('//example.com')).toBeNull();
  });

  it('merges the digests of several projects so every total is the sum of the projects (AGT-5116)', () => {
    const [m1, m2, m3, m4] = fixtureMilestones();
    const app = fixtureMilestoneList([m1, m2]);
    const platform = fixtureMilestoneList([m3, m4].map(milestone => ({ ...milestone, project: 'Demo Platform' })));
    const merged = mergeMilestoneLists([app, platform]);

    expect(merged.milestones.map(milestone => milestone.id)).toEqual(['MS-4', 'MS-3', 'MS-2', 'MS-1']);
    expect(merged.summary.unreadCount).toBe(app.summary.unreadCount + platform.summary.unreadCount);
    expect(merged.summary.teamMemberDecisions).toBe(app.summary.teamMemberDecisions + platform.summary.teamMemberDecisions);
    expect(merged.summary.ownerDecisions).toBe(app.summary.ownerDecisions + platform.summary.ownerDecisions);
    const counted = merged.summary.teamMemberDecisions + merged.summary.ownerDecisions;
    expect(merged.summary.autonomyShare).toBe(counted ? merged.summary.teamMemberDecisions / counted : null);
    expect(merged.summary.openCourseCorrections).toHaveLength(
      app.summary.openCourseCorrections.length + platform.summary.openCourseCorrections.length);
    const lines = (areas: { linesAdded: number }[]) => areas.reduce((total, area) => total + area.linesAdded, 0);
    expect(lines(merged.summary.codeChangeByArea)).toBe(lines(app.summary.codeChangeByArea) + lines(platform.summary.codeChangeByArea));
    expect(new Set(merged.summary.codeChangeByArea.map(area => area.area)).size).toBe(merged.summary.codeChangeByArea.length);
    expect(merged.days.map(day => day.date)).toEqual([...new Set([...app.days, ...platform.days].map(day => day.date))].sort().reverse());
    expect(merged.days.reduce((total, day) => total + day.milestoneCount, 0)).toBe(4);
    expect(chaptersOf(merged).flatMap(chapter => chapter.milestones)).toHaveLength(4);
  });

  it('merges nothing into an empty digest without an autonomy share', () => {
    const merged = mergeMilestoneLists([]);
    expect(merged.milestones).toEqual([]);
    expect(merged.summary.autonomyShare).toBeNull();
  });
});
