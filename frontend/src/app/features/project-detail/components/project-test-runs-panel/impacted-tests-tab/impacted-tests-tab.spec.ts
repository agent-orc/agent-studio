import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { type ImpactedTestsCardAudit, type ImpactedTestsCardList } from './impacted-tests.model';
import { ImpactedTestsTabComponent } from './impacted-tests-tab';

const cardList: ImpactedTestsCardList = {
  cards: [{ cardKey: 'AGT-1', title: 'Add foo', reviewedAt: '2027-01-01T00:00:00Z' }],
};

const structuredAudit: ImpactedTestsCardAudit = {
  cardKey: 'AGT-1', title: 'Add foo', mode: 'structured',
  audit: {
    files: [
      { path: 'backend.Tests/FooTests.cs', project: 'backend.Tests', order: 0, partOfChange: true, changedSource: true, selected: true,
        estimatedSeconds: 1, cases: 1, matchedTypes: [], classes: ['FooTests'] },
      { path: 'backend.Tests/BarTests.cs', project: 'backend.Tests', order: 1, partOfChange: false, selected: true,
        estimatedSeconds: 150, cases: 5, matchedTypes: [{ type: 'Bar', testFileCount: 1 }], classes: ['BarTests'] },
    ],
    totalMatchedFiles: 2, totalSeconds: 151, timeLimitMinutes: 10,
  },
  limits: [
    { limitMinutes: 2, isReviewLimit: false, selectedPaths: ['backend.Tests/FooTests.cs'], filesRun: 1, filesMatched: 2, filesWaiting: 1, runSeconds: 1, totalSeconds: 151, earlierRedCaught: 0 },
    { limitMinutes: 5, isReviewLimit: false, selectedPaths: ['backend.Tests/FooTests.cs', 'backend.Tests/BarTests.cs'], filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
    { limitMinutes: 10, isReviewLimit: true, selectedPaths: ['backend.Tests/FooTests.cs', 'backend.Tests/BarTests.cs'], filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
    { limitMinutes: 20, isReviewLimit: false, selectedPaths: ['backend.Tests/FooTests.cs', 'backend.Tests/BarTests.cs'], filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
  ],
  earlierRedMatched: 3, redTests: [{
    incidentId: 'incident-bar', testName: 'BarTests.DoesThing', matchedFilePath: 'backend.Tests/BarTests.cs', matchedFileOrder: 1, matchedFileEstimatedSeconds: 150,
    limits: [{ limitMinutes: 2, found: false }, { limitMinutes: 5, found: true }, { limitMinutes: 10, found: true }, { limitMinutes: 20, found: true }],
  }],
};

const legacyAudit: ImpactedTestsCardAudit = {
  cardKey: 'AGT-2', title: 'Legacy change', mode: 'legacy',
  audit: {
    files: [{ path: 'backend.Tests/OldTests.cs', project: 'backend.Tests', order: 1, partOfChange: false, selected: true,
      estimatedSeconds: 3, cases: 0, matchedTypes: [], classes: [] }],
    totalMatchedFiles: 1, totalSeconds: 3, timeLimitMinutes: 10,
  },
  limits: [
    { limitMinutes: 2, isReviewLimit: false, selectedPaths: ['backend.Tests/OldTests.cs'], filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 5, isReviewLimit: false, selectedPaths: ['backend.Tests/OldTests.cs'], filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 10, isReviewLimit: true, selectedPaths: ['backend.Tests/OldTests.cs'], filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 20, isReviewLimit: false, selectedPaths: ['backend.Tests/OldTests.cs'], filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
  ],
  earlierRedMatched: 0, redTests: [],
};

const noMatchAudit: ImpactedTestsCardAudit = { cardKey: 'AGT-3', title: 'No match change', mode: 'noMatch', audit: null, limits: [], earlierRedMatched: 0, redTests: [] };

async function setUp(card: string | null) {
  TestBed.configureTestingModule({
    imports: [ImpactedTestsTabComponent],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(ImpactedTestsTabComponent);
  fixture.componentRef.setInput('projectName', 'demo');
  fixture.componentRef.setInput('selectedCard', card);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);

  // The detail request stays open until flushAudit supplies its response.
  if (card === null) {
    http.expectOne(req => req.url === '/api/projects/demo/impacted-tests/cards').flush(cardList);
    await fixture.whenStable();
    fixture.detectChanges();
  }
  return { fixture, http, host: fixture.nativeElement as HTMLElement };
}

async function flushAudit(fixture: ReturnType<typeof TestBed.createComponent<ImpactedTestsTabComponent>>,
  http: HttpTestingController, card: string, audit: ImpactedTestsCardAudit) {
  http.expectOne(req => req.url === `/api/projects/demo/impacted-tests/cards/${card}`).flush(audit);
  await fixture.whenStable();
  fixture.detectChanges();
}

function byText(host: HTMLElement, selector: string, text: string): HTMLElement | undefined {
  return Array.from(host.querySelectorAll<HTMLElement>(selector)).find(el => el.textContent?.trim().includes(text));
}

describe('ImpactedTestsTabComponent', () => {
  it('retries a failed card search with the same project and key', async () => {
    const { fixture, http, host } = await setUp(null);
    const input = host.querySelector<HTMLInputElement>('[data-testid="impacted-tests-search"]')!;
    input.value = 'AGT-1';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    const search = '/api/projects/demo/impacted-tests/cards?search=AGT-1';
    http.expectOne(search).flush({}, { status: 503, statusText: 'Unavailable' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('Could not load cards');
    byText(host, 'button', 'Try again')!.click();
    fixture.detectChanges();
    http.expectOne(search).flush(cardList);
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.querySelector('[role="option"]')?.textContent).toContain('AGT-1');
    input.focus();
    fixture.detectChanges();
    const down = new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true });
    input.dispatchEvent(down);
    expect(down.defaultPrevented).toBe(true);
    expect(document.activeElement).toBe(host.querySelector('[role="option"]'));
    http.verify();
  });

  it('loads the list only for the picker and keeps the selected key when a read fails', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const url = '/api/projects/demo/impacted-tests/cards/AGT-1';
    http.expectNone(req => req.url.endsWith('/cards'));
    http.expectOne(url).flush({}, { status: 404, statusText: 'Missing review' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.textContent).toContain('AGT-1');
    expect(host.querySelector('[role="alert"]')).toBeTruthy();
    byText(host, 'button', 'Try again')!.click();
    fixture.detectChanges();
    await flushAudit(fixture, http, 'AGT-1', structuredAudit);
    expect(host.textContent).toContain('2 of 2');
    http.verify();
  });

  it('keeps the identity of two incidents for the same test across a reordered snapshot', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const first = structuredAudit.redTests[0];
    const second = { ...first, incidentId: 'incident-repeat' };
    await flushAudit(fixture, http, 'AGT-1', { ...structuredAudit, redTests: [first, second] });
    const panel = host.querySelector('[data-testid="impacted-tests-history"]')!;
    const original = panel.querySelectorAll('strong');
    expect(original.length).toBe(2);

    fixture.componentInstance.audit.set({ ...structuredAudit, redTests: [second, first] });
    fixture.detectChanges();

    expect(panel.querySelectorAll('strong')[0]).toBe(original[1]);
    expect(panel.querySelectorAll('strong')[1]).toBe(original[0]);
    http.verify();
  });

  it('uses the same server decisions for rows and totals, including shadow overrides', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const shadow = { ...structuredAudit, limits: structuredAudit.limits.map(limit =>
      limit.isReviewLimit ? { ...limit, selectedPaths: ['backend.Tests/FooTests.cs'], filesRun: 1,
        filesWaiting: 1, runSeconds: 1 } : limit) };
    await flushAudit(fixture, http, 'AGT-1', shadow);
    expect(host.textContent).toContain('1 of 2');
    expect(host.textContent).toContain('Waits');
    expect(host.textContent).toContain('The review misses the fault');
    expect(host.textContent).toContain('Was red');
    expect(host.textContent).toContain('Uses Bar (1 test file)');
  });

  it('uses the project history in all mode even when this card has no fault panel', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const clean = { ...structuredAudit, earlierRedMatched: 7, redTests: [] };
    await flushAudit(fixture, http, 'AGT-1', clean);
    byText(host, 'button', 'All that match')!.click();
    fixture.detectChanges();
    expect(host.textContent).toContain('7 of 7');
    expect(host.textContent).not.toContain('Tests that later turned red on this change');
    expect(host.textContent).not.toContain('Tests that later turned red');
    expect(host.textContent).toContain('60 days');
  });

  it('distinguishes capped totals from listed calculations', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const capped = { ...structuredAudit, audit: { ...structuredAudit.audit!, totalMatchedFiles: 503 } };
    await flushAudit(fixture, http, 'AGT-1', capped);
    expect(host.textContent).toContain('501 files are not listed');
    byText(host, 'button', 'All that match')!.click();
    fixture.detectChanges();
    expect(host.textContent).toContain('2 of 2');
    expect(host.textContent).toContain('only the listed files');
  });

  it('shows recorded decisions without assuming the closest-first order for legacy rows', async () => {
    const { fixture, http, host } = await setUp('AGT-2');
    const record = { ...legacyAudit, audit: { ...legacyAudit.audit!, files: [
      { ...legacyAudit.audit!.files[0], estimatedSeconds: 700 },
    ] } };
    await flushAudit(fixture, http, 'AGT-2', record);
    expect(host.textContent).toContain('Studio did not store');
    expect(host.textContent).not.toContain('Waits');
    expect(host.textContent).not.toContain('closest first');
    expect(host.querySelector('input[type="range"]')).toBeNull();
  });

  it('uses the entire recorded totals while displaying the chosen rows first', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    const capped = { ...structuredAudit, audit: { ...structuredAudit.audit!, totalMatchedFiles: 503 },
      limits: structuredAudit.limits.map(limit => limit.isReviewLimit ? {
        ...limit, filesMatched: 503, filesRun: 501, filesWaiting: 2, runSeconds: 640, totalSeconds: 960,
      } : limit) };
    await flushAudit(fixture, http, 'AGT-1', capped);
    expect(host.textContent).toContain('501 of 503');
    expect(host.textContent).toContain('10 min 40 s of 16 min 0 s');
    expect(host.textContent).toContain('501 files are not listed');
    expect(host.textContent).toContain('include all 503 files');
  });

  it('lists matching cards and emits the chosen key', async () => {
    const { fixture, http, host } = await setUp(null);
    expect(host.textContent).toContain('Choose a card to see its impacted tests');

    let chosen: string | null | undefined;
    fixture.componentInstance.cardChange.subscribe(value => chosen = value);
    const input = host.querySelector<HTMLInputElement>('[data-testid="impacted-tests-search"]')!;
    input.dispatchEvent(new FocusEvent('focus'));
    fixture.detectChanges();
    const option = host.querySelector<HTMLElement>('[data-testid="impacted-tests-option-AGT-1"]')!;
    option.click();
    expect(chosen).toBe('AGT-1');
    http.verify();
  });

  it('renders the structured audit at the review\'s own limit by default, then lets the slider change the outcome without a new request', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    await flushAudit(fixture, http, 'AGT-1', structuredAudit);

    // Default slider position is the limit the review itself used (10 min): both files run.
    expect(host.textContent).toContain('2 of 2');
    expect(host.textContent).toContain('This is what the review ran.');
    expect(host.textContent).toContain('The review finds the fault');

    // Dragging to the 2-minute step defers the expensive BarTests.cs file.
    const slider = host.querySelector<HTMLInputElement>('#impacted-tests-slider')!;
    slider.value = '0';
    slider.dispatchEvent(new Event('input'));
    fixture.detectChanges();

    expect(host.textContent).toContain('1 of 2');
    expect(host.textContent).toContain('Calculated using a different limit. The review used 10 min.');
    expect(host.textContent).toContain('The review misses the fault');
    http.verify();
  });

  it('shows every matched file when "All that match" is chosen, regardless of the slider', async () => {
    const { fixture, http, host } = await setUp('AGT-1');
    await flushAudit(fixture, http, 'AGT-1', structuredAudit);

    const allOption = byText(host, 'button', 'All that match')!;
    allOption.click();
    fixture.detectChanges();

    expect(host.textContent).toContain('2 of 2');
    expect(host.textContent).toContain('The review finds the fault');
    expect(host.textContent).toContain('3 of 3');
    expect(host.textContent).toContain('Calculation');
    http.verify();
  });

  it('shows the missing reasons note and the legacy fallback text for an older review', async () => {
    const { fixture, http, host } = await setUp('AGT-2');
    await flushAudit(fixture, http, 'AGT-2', legacyAudit);

    expect(host.textContent).toContain('Studio did not store');
    expect(host.textContent).toContain('From an older review');
    expect(host.querySelector('[data-testid="impacted-tests-tiles"]')?.textContent).toContain('Unknown');
    http.verify();
  });

  it('shows its own empty state for a change that matched no test file', async () => {
    const { fixture, http, host } = await setUp('AGT-3');
    await flushAudit(fixture, http, 'AGT-3', noMatchAudit);

    expect(host.textContent).toContain('No matching test files recorded');
    expect(host.querySelector('.studio-metric-grid')).toBeNull();
    http.verify();
  });
});
