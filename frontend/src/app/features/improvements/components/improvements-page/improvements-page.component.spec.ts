import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';
import type { ImprovementCardsResponse, ImprovementLossList, MissedFaultList } from '../../models/improvements.model';
import { improvementCard, improvementCardsFixture, lossListFixture, missedFault, missedFaultList, missedFaultsFixture } from './improvements-fixtures';
import { ImprovementsPageComponent } from './improvements-page.component';

const CARDS_URL = '/api/projects/Demo%20One/improvements';
const LOSSES_URL = `${CARDS_URL}/losses`;
const MISSED_URL = `${CARDS_URL}/missed-faults`;
const NO_LIST: ImprovementLossList = { day: null, finishedCards: null, losses: [], overlapNote: 'note' };

describe('ImprovementsPageComponent', () => {
  let fixture: ComponentFixture<ImprovementsPageComponent>;
  let http: HttpTestingController;
  const open = vi.fn();

  beforeEach(() => {
    open.mockClear();
    TestBed.configureTestingModule({
      imports: [ImprovementsPageComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: StudioTabStateService, useValue: { open } },
        { provide: WorkspaceScopeService, useValue: { projects: signal([{ displayName: 'Demo One' }, { displayName: 'Demo Two' }]) } },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(ImprovementsPageComponent);
    fixture.componentRef.setInput('projectName', 'Demo One');
    fixture.detectChanges();
  });

  afterEach(() => http.verify());

  const host = () => fixture.nativeElement as HTMLElement;
  const text = (element: Element | null | undefined) => element?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
  const byId = (id: string) => host().querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const row = (key: string) => host().querySelector<HTMLElement>(`[data-loss="${key}"]`)!;
  const card = (key: string) => host().querySelector<HTMLElement>(`[data-card="${key}"]`)!;
  /** The words of an element; neighbouring elements have no space between them in the page. */
  const words = (element: Element | null): string => {
    const walker = document.createTreeWalker(element!, NodeFilter.SHOW_TEXT);
    const parts: string[] = [];
    while (walker.nextNode()) parts.push(walker.currentNode.textContent ?? '');
    return parts.join(' ').replace(/\s+/g, ' ').trim();
  };
  const step = (key: string, name: string) => words(card(key).querySelector(`[data-step="${name}"]`));
  const keys = () => [...host().querySelectorAll('[data-loss]')].map(item => item.getAttribute('data-loss'));

  async function answer(losses: ImprovementLossList = lossListFixture(), cards: ImprovementCardsResponse = improvementCardsFixture(),
    missed: MissedFaultList = missedFaultsFixture()) {
    http.expectOne(LOSSES_URL).flush(losses);
    http.expectOne(CARDS_URL).flush(cards);
    http.expectOne(MISSED_URL).flush(missed);
    await fixture.whenStable();
  }

  it('shows the eight rows with the most hours, sorted, and the rest after "Show all"', async () => {
    await answer();
    expect(byId('improvements-meta')?.textContent?.trim()).toBe('Seven days up to 27 Dec. 154 finished cards.');
    expect(keys()).toEqual(['coding.build', 'wait.integration-lane', 'coding.model', 'coding.tests',
      'wait.review-slot', 'rework.findings', 'review.tests', 'coding.e2e']);
    expect(text(row('coding.build'))).toContain('75 h');
    expect(text(row('coding.build'))).toContain('29 min per card');
    expect(row('coding.build').querySelector<HTMLElement>('.loss__bar')!.style.width).toBe('100%');
    expect(parseFloat(row('coding.tests').querySelector<HTMLElement>('.loss__bar')!.style.width)).toBeCloseTo(58.6, 1);
    expect(text(byId('improvements-overlap'))).toBe('Extra rounds are part of the coding hours above.');

    byId('improvements-show-all')!.click();
    await fixture.whenStable();
    expect(keys()).toHaveLength(10);
    expect(keys().slice(-2)).toEqual(['rework.conflict', 'coding.lint']);
  });

  it('leaves out the count of finished cards for a list stored without it', async () => {
    await answer({ ...lossListFixture(), finishedCards: null });
    expect(text(byId('improvements-meta'))).toBe('Seven days up to 27 Dec.');
  });

  it.each([
    ['coding.build', 'less', '-12 % less', true],
    ['wait.integration-lane', 'more', '+24 % more', true],
    ['coding.model', 'none', 'No change', false],
    ['rework.findings', 'none', 'No comparison', false],
  ])('names the change of %s in words', async (key, direction, words, arrow) => {
    await answer();
    const change = row(key).querySelector('.loss__change')!;
    expect(change.getAttribute('data-direction')).toBe(direction);
    expect(text(change)).toBe(words);
    expect(change.querySelector('app-icon') !== null).toBe(arrow);
  });

  it('opens a row with its example cards as links and closes it again', async () => {
    await answer();
    const button = row('wait.integration-lane').querySelector('button')!;
    expect(button.getAttribute('aria-expanded')).toBe('false');
    button.click();
    await fixture.whenStable();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect([...row('wait.integration-lane').querySelectorAll('a')].map(link => [text(link), link.getAttribute('href')])).toEqual([
      ['AGT-5410', '#/tasks/AGT-5410'], ['AGT-5377', '#/tasks/AGT-5377'], ['AGT-5398', '#/tasks/AGT-5398'],
    ]);
    button.click();
    row('coding.build').querySelector('button')!.click();
    await fixture.whenStable();
    expect(row('wait.integration-lane').querySelector('a')).toBeNull();
    expect(text(row('coding.build'))).toContain('This figure has no example cards.');
  });

  it('shows planned and measuring cards with target and result day', async () => {
    await answer(NO_LIST, { cards: [
      improvementCard('AGT-1', { state: 'measuring', liveSince: '2026-12-27T23:30:00Z' }),
      improvementCard('AGT-2', { startMinutesPerCard: null, targetMinutesPerCard: 4.5 }),
    ] });
    const work = byId('improvements-work')!;
    expect(card('AGT-1').querySelector('a')!.getAttribute('href')).toBe('#/tasks/AGT-1');
    const cells = (key: string) => [...card(key).children].slice(0, 2).map(text);
    expect(cells('AGT-1')).toEqual(['AGT-1 Improvement AGT-1', 'Result on 4 Jan']);
    expect(cells('AGT-2')).toEqual(['AGT-2 Improvement AGT-2', 'Waits for its deploy']);
    expect(step('AGT-1', 'fault')).toBe('Fault Builds in coding runs 29 min per card, target 20');
    expect(step('AGT-2', 'fault')).toBe('Fault Builds in coding runs Target 4.5 min per card');
    expect(work.querySelectorAll('[data-card]')).toHaveLength(2);
  });

  it('shows the four outcomes with the compared values and the reason', async () => {
    await answer();
    const badge = (key: string) => {
      const element = card(key).querySelector('[data-testid="improvements-outcome"]')!;
      return [text(element), element.getAttribute('data-tone')];
    };
    expect(badge('AGT-5312')).toEqual(['Better', 'success']);
    expect(badge('AGT-5298')).toEqual(['Worse', 'danger']);
    expect(badge('AGT-5270')).toEqual(['No visible effect', 'neutral']);
    expect(badge('AGT-5255')).toEqual(['Not attributable', 'warning']);
    expect(words(card('AGT-5312'))).toContain('Before 29 min After 18 min');
    // The start value is 29.4 here; the outcome compares with the week before the deploy.
    expect(words(card('AGT-5298'))).toContain('Before 9.5 min After 14 min');
    expect(text(card('AGT-5255'))).toContain('went live in the measured weeks: AGT-5261.');
  });

  it('shows at most ten closed checks and says which value is missing', async () => {
    await answer(NO_LIST, { cards: Array.from({ length: 12 }, (_, index) => improvementCard(`AGT-${index}`, {
      state: 'closed', outcome: 'not-attributable', beforeMinutesPerCard: index === 0 ? 29.4 : null, afterMinutesPerCard: index === 1 ? 18 : null })) });
    const shown = [...byId('improvements-closed')!.querySelectorAll('[data-card]')].map(item => item.getAttribute('data-card'));
    expect(shown).toHaveLength(10);
    expect(shown[0]).toBe('AGT-0');
    expect(step('AGT-0', 'result')).toBe('Result Before 29 min After No value');
    expect(step('AGT-1', 'result')).toBe('Result Before No value After 18 min');
    expect(step('AGT-2', 'result')).toBe('Result Not recorded');
  });

  it('shows every card in work and every closed check with its six steps', async () => {
    await answer();
    const names = (key: string) => [...card(key).querySelectorAll('[data-step]')].map(item => item.getAttribute('data-step'));
    for (const key of ['AGT-5431', 'AGT-5440', 'AGT-5312', 'AGT-5298', 'AGT-5270', 'AGT-5255'])
      expect(names(key)).toEqual(['fault', 'cause', 'proposal', 'trial', 'result', 'standard']);
  });

  it('explains missing data', async () => {
    await answer(NO_LIST, { cards: [] });
    expect(text(byId('improvements-no-list'))).toBe('The first list appears tomorrow morning.');
    expect(text(byId('improvements-work'))).toContain('No improvement card is in work.');
    expect(text(byId('improvements-closed'))).toContain('Results appear eight days after a deploy.');
    expect(text(byId('improvements-meta'))).toBe('');
  });

  it('keeps the other section when one request fails and loads again on "Try again"', async () => {
    http.expectOne(LOSSES_URL).flush({}, { status: 500, statusText: 'Server Error' });
    http.expectOne(CARDS_URL).flush(improvementCardsFixture());
    http.expectOne(MISSED_URL).flush(missedFaultsFixture());
    await fixture.whenStable();
    const error = byId('improvements-losses-error')!;
    expect(error.getAttribute('role')).toBe('alert');
    expect(card('AGT-5312')).toBeTruthy();

    error.querySelector('button')!.click();
    fixture.detectChanges();
    http.expectOne(LOSSES_URL).flush(lossListFixture());
    await fixture.whenStable();
    expect(text(error.querySelector('button'))).toBe('Try again');
    expect(byId('improvements-losses-error')).toBeNull();
    expect(keys()).toHaveLength(8);
  });

  it('retries the cards on their own', async () => {
    http.expectOne(LOSSES_URL).flush(lossListFixture());
    http.expectOne(CARDS_URL).flush({}, { status: 500, statusText: 'Server Error' });
    http.expectOne(MISSED_URL).flush(missedFaultsFixture());
    await fixture.whenStable();
    expect(byId('improvements-work')).toBeNull();
    byId('improvements-cards-error')!.querySelector('button')!.click();
    fixture.detectChanges();
    http.expectOne(CARDS_URL).flush(improvementCardsFixture());
    await fixture.whenStable();
    expect(byId('improvements-work')!.querySelectorAll('[data-card]')).toHaveLength(2);
  });

  const reason = (key: string) => host().querySelector<HTMLElement>(`[data-reason="${key}"]`)!;
  const counts = () => [...host().querySelectorAll('[data-reason]')].map(item =>
    `${text(item.querySelector('.reason__label'))} ${text(item.querySelector('.reason__count'))}`);

  it('counts the missed faults per reason and opens them with links to the card and the run', async () => {
    await answer();
    expect(counts()).toEqual(['A rule test was not selected 2', 'The test was not selected 1', 'The test was selected and green 0',
      'The reason is unknown 1']);
    expect(text(byId('improvements-missed'))).toContain('in the last 30 days');
    // A reason without faults has nothing to open.
    expect(reason('selected-and-green').querySelector('button')).toBeNull();

    const button = reason('not-selected-rule-test').querySelector('button')!;
    expect(button.getAttribute('aria-expanded')).toBe('false');
    button.click();
    await fixture.whenStable();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    const faults = [...reason('not-selected-rule-test').querySelectorAll('.fault')];
    expect(faults).toHaveLength(2);
    expect(text(faults[0])).toContain('FeatureFolderBoundaryTests.Every_backend_file_belongs_to_one_feature_folder');
    expect(text(faults[0])).toContain('Red on 24 Dec, 3.5 h after the integration');
    expect([...faults[0].querySelectorAll('a')].map(link => [text(link), link.getAttribute('href')])).toEqual([
      ['AGT-5402', '#/tasks/AGT-5402'],
      ['Open the run', '#/projects/demo-one/deploy?view=operations&run=pm-window-20261224-1'],
    ]);
  });

  it('says that no fault was missed', async () => {
    await answer(lossListFixture(), improvementCardsFixture(), missedFaultList());
    expect(text(byId('improvements-no-missed'))).toBe('The full check confirmed no fault of a card in the last 30 days.');
    expect(counts()).toEqual([]);
  });

  it('shows faults that all have an unknown reason, also without a card and a merge time', async () => {
    await answer(lossListFixture(), improvementCardsFixture(), missedFaultList({
      unknown: [missedFault('Demo.Tests.One', null, 'run-1', { hoursToRed: null }), missedFault('Demo.Tests.Two', 'AGT-7', 'run-2')],
    }));
    expect(counts()).toEqual(['A rule test was not selected 0', 'The test was not selected 0', 'The test was selected and green 0',
      'The reason is unknown 2']);
    reason('unknown').querySelector('button')!.click();
    await fixture.whenStable();
    const [first, second] = [...reason('unknown').querySelectorAll('.fault')];
    expect([...first.querySelectorAll('span span, a, .fault__test')].map(text)).toEqual(['Demo.Tests.One', 'Red on 24 Dec', 'No card', 'Open the run']);
    expect(second.querySelectorAll('a')).toHaveLength(2);
  });

  it('retries the missed faults on their own', async () => {
    http.expectOne(LOSSES_URL).flush(lossListFixture());
    http.expectOne(CARDS_URL).flush(improvementCardsFixture());
    http.expectOne(MISSED_URL).flush({}, { status: 500, statusText: 'Server Error' });
    await fixture.whenStable();
    expect(keys()).toHaveLength(8);
    byId('improvements-missed-error')!.querySelector('button')!.click();
    fixture.detectChanges();
    http.expectOne(MISSED_URL).flush(missedFaultsFixture());
    await fixture.whenStable();
    expect(counts()).toHaveLength(4);
  });

  it('offers the workspace projects without an "All projects" choice and opens the chosen one', async () => {
    await answer();
    const select = byId('improvements-project') as HTMLSelectElement;
    expect([...select.options].map(option => option.value)).toEqual(['Demo One', 'Demo Two']);
    expect(select.value).toBe('Demo One');
    select.value = 'Demo Two';
    select.dispatchEvent(new Event('change'));
    expect(open).toHaveBeenCalledWith({ kind: 'hub', projectName: 'Demo Two', section: 'improvements' });
  });
});
