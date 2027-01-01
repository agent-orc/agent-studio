import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { selectedPaths, type ImpactedTestsCardAudit, type ImpactedTestsCardList } from './impacted-tests.model';
import { ImpactedTestsTabComponent } from './impacted-tests-tab';

const cardList: ImpactedTestsCardList = {
  cards: [{ cardKey: 'AGT-1', title: 'Add foo', reviewedAt: '2027-01-01T00:00:00Z' }],
};

const structuredAudit: ImpactedTestsCardAudit = {
  cardKey: 'AGT-1', title: 'Add foo', mode: 'structured',
  audit: {
    files: [
      { path: 'backend.Tests/FooTests.cs', project: 'backend.Tests', order: 0, partOfChange: true,
        estimatedSeconds: 1, cases: 1, matchedTypes: [], classes: ['FooTests'] },
      { path: 'backend.Tests/BarTests.cs', project: 'backend.Tests', order: 1, partOfChange: false,
        estimatedSeconds: 150, cases: 5, matchedTypes: [{ type: 'Bar', testFileCount: 1 }], classes: ['BarTests'] },
    ],
    totalMatchedFiles: 2, totalSeconds: 151, timeLimitMinutes: 10,
  },
  limits: [
    { limitMinutes: 2, isReviewLimit: false, filesRun: 1, filesMatched: 2, filesWaiting: 1, runSeconds: 1, totalSeconds: 151, earlierRedCaught: 0 },
    { limitMinutes: 5, isReviewLimit: false, filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
    { limitMinutes: 10, isReviewLimit: true, filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
    { limitMinutes: 20, isReviewLimit: false, filesRun: 2, filesMatched: 2, filesWaiting: 0, runSeconds: 151, totalSeconds: 151, earlierRedCaught: 1 },
  ],
  redTests: [{
    testName: 'BarTests.DoesThing', matchedFilePath: 'backend.Tests/BarTests.cs', matchedFileOrder: 1, matchedFileEstimatedSeconds: 150,
    limits: [{ limitMinutes: 2, found: false }, { limitMinutes: 5, found: true }, { limitMinutes: 10, found: true }, { limitMinutes: 20, found: true }],
  }],
};

const legacyAudit: ImpactedTestsCardAudit = {
  cardKey: 'AGT-2', title: 'Legacy change', mode: 'legacy',
  audit: {
    files: [{ path: 'backend.Tests/OldTests.cs', project: 'backend.Tests', order: 1, partOfChange: false,
      estimatedSeconds: 3, cases: 0, matchedTypes: [], classes: [] }],
    totalMatchedFiles: 1, totalSeconds: 3, timeLimitMinutes: 10,
  },
  limits: [
    { limitMinutes: 2, isReviewLimit: false, filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 5, isReviewLimit: false, filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 10, isReviewLimit: true, filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
    { limitMinutes: 20, isReviewLimit: false, filesRun: 1, filesMatched: 1, filesWaiting: 0, runSeconds: 3, totalSeconds: 3, earlierRedCaught: 0 },
  ],
  redTests: [],
};

const noMatchAudit: ImpactedTestsCardAudit = { cardKey: 'AGT-3', title: 'No match change', mode: 'noMatch', audit: null, limits: [], redTests: [] };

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
  http.expectOne(req => req.url === '/api/projects/demo/impacted-tests/cards').flush(card === null ? cardList : { cards: [] });
  // A selected card also leaves the audit request outstanding: awaiting stability here, before
  // the caller flushes it via flushAudit, would hang forever waiting on that unflushed request.
  if (card === null) {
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
  it('replays the review\'s own cut the same way the backend does for a deferred and a fitting limit', () => {
    const files = structuredAudit.audit!.files;
    expect(selectedPaths(files, 2).size).toBe(1);
    expect(selectedPaths(files, 2).has('backend.Tests/FooTests.cs')).toBe(true);
    expect(selectedPaths(files, 5).size).toBe(2);
    expect(selectedPaths(files, 5).has('backend.Tests/BarTests.cs')).toBe(true);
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
    expect(host.textContent).toContain('Calculated — the review used 10 min.');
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
    http.verify();
  });

  it('shows the pre-AGT-5785 note and the legacy fallback text for an older review', async () => {
    const { fixture, http, host } = await setUp('AGT-2');
    await flushAudit(fixture, http, 'AGT-2', legacyAudit);

    expect(host.textContent).toContain('pre-AGT-5785 review');
    expect(host.textContent).toContain('From an older review');
    http.verify();
  });

  it('shows its own empty state for a change that matched no test file', async () => {
    const { fixture, http, host } = await setUp('AGT-3');
    await flushAudit(fixture, http, 'AGT-3', noMatchAudit);

    expect(host.textContent).toContain('This change matched no test file');
    expect(host.querySelector('.studio-metric-grid')).toBeNull();
    http.verify();
  });
});
