import { describe, expect, it } from 'vitest';
import { JOURNAL_SINCE, journalEntriesFixture } from '../testing/journal-fixtures';
import { decisionHref, journalSections, responsibleText, sourceLinks, whenText } from './journal-text';

describe('journal text (AGT-5599)', () => {
  const [deploy, decision, check, milestone] = journalEntriesFixture();

  it('names the day of an entry as a person says it', () => {
    const now = new Date(2026, 11, 28, 12, 0);
    const when = (...parts: [number, number, number, number, number]) => whenText(new Date(...parts).toISOString(), now);
    expect(when(2026, 11, 28, 0, 5)).toBe('Today 00:05');
    expect(when(2026, 11, 27, 23, 50)).toBe('Yesterday 23:50');
    expect(when(2026, 11, 24, 16, 5)).toBe('24 Dec 16:05');
    expect(when(2025, 11, 24, 16, 5)).toBe('24 Dec 2025 16:05');
  });

  it('splits the list at the last visit', () => {
    const entries = journalEntriesFixture();
    expect(journalSections(entries, JOURNAL_SINCE).map(section => [section.title, section.entries.length]))
      .toEqual([['New since your last visit', 2], ['Earlier', 5]]);
    expect(journalSections(entries, '2026-12-01T00:00:00Z').map(section => section.title)).toEqual(['New since your last visit']);
    for (const since of [null, '2026-12-28T11:00:00Z']) expect(journalSections(entries, since).map(section => section.title)).toEqual([null]);
    expect(journalSections([], JOURNAL_SINCE)).toEqual([]);
  });

  it('leads to the pages of the Studio, and on the phone to the pages a phone has', () => {
    const hrefs = (phone: boolean) => [deploy, decision, check, milestone].map(entry => sourceLinks(entry, phone).map(source => source.href));
    expect(hrefs(false)).toEqual([
      ['#/tasks/DEMO-41', '#/delivery/history'], ['#/tasks/DEMO-52'], ['#/tasks/DEMO-30', null],
      ['#/progress/fixture-project', '#/decisions/DEC-DEMO-7'],
    ]);
    expect(hrefs(true)).toEqual([['#/m/card/DEMO-41', null], ['#/m/card/DEMO-52'], ['#/m/card/DEMO-30', null], [null, '#/decisions/DEC-DEMO-7']]);
    const dossier = { ...decision, links: [{ kind: 'dossier' as const, id: 'two servers', label: 'Dossier' }] };
    expect([false, true].map(phone => sourceLinks(dossier, phone)[0].href))
      .toEqual(['#/projects/PROJ-001/workbenches/two%20servers', '#/m/read/PROJ-001/two%20servers']);
    expect(sourceLinks({ ...dossier, projectId: null }, false)[0].href).toBeNull();
    expect([false, true].map(phone => decisionHref(decision, phone))).toEqual(['#/decisions', '#/m/decide/card%7CDEMO-52%7C0']);
    expect(decisionHref(deploy, false)).toBeNull();
  });

  it('shows the name of a stored actor', () => {
    expect(['human:Sam', 'Team lead', '', null].map(responsibleText)).toEqual(['Sam', 'Team lead', null, null]);
  });
});
