import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import type { CardTestsView } from '../../../../models/card-tests.model';
import type { TaskInfo } from '../../../../models/task.model';
import { CardTestsService } from '../../services/card-tests.service';
import { CardTestsComponent } from './card-tests';
import { durationText, readableName } from './card-tests-text';
import { cardTests, deliveredCardTests } from './testing/card-tests-fixtures';

const url = '/api/tasks/DEMO-7/tests?project=Demo';
const task = { id: 'DEMO-7', key: 'DEMO-7', projectName: 'Demo', state: '5-human-review' } as TaskInfo;

/** The text of an element with one space between the texts of its parts. */
function textOf(element: Element | null | undefined): string {
  if (!element) return '';
  const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
  const parts: string[] = [];
  while (walker.nextNode()) parts.push(walker.currentNode.textContent ?? '');
  return parts.join(' ').replace(/\s+/g, ' ').trim();
}

function setup(): { fixture: ComponentFixture<CardTestsComponent>; http: HttpTestingController; service: CardTestsService;
  text: (id: string) => string; all: (selector: string) => HTMLElement[] } {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), CardTestsService] });
  const fixture = TestBed.createComponent(CardTestsComponent);
  const element = fixture.nativeElement as HTMLElement;
  fixture.componentRef.setInput('task', task);
  const service = TestBed.inject(CardTestsService);
  service.load('DEMO-7', 'Demo', '1');
  fixture.detectChanges();
  return {
    fixture, service, http: TestBed.inject(HttpTestingController),
    text: id => textOf(element.querySelector(`[data-testid="${id}"]`)),
    all: selector => [...element.querySelectorAll<HTMLElement>(selector)],
  };
}

function shown(view: CardTestsView) {
  const page = setup();
  page.http.expectOne(url).flush(view);
  page.fixture.detectChanges();
  return page;
}

describe('CardTestsComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('shows the three figures, which equal the rows below', () => {
    const view = deliveredCardTests();
    const { text } = shown(view);
    expect(text('card-test-figures')).toContain('New tests 7 in 4 files');
    expect(text('card-test-figures')).toContain('Tests in the files it touches 13 6 test files');
    expect(text('card-test-figures')).toMatch(/Lines with a test 67\.6 % 1,500 of 2,220 in the changed files/);
    expect(view.files.flatMap(file => file.tests)).toHaveLength(13);
  });

  it('lists every round and the develop check with result, checks, machine and duration', () => {
    const { text } = shown(deliveredCardTests());
    expect(text('card-check-rev-1')).toMatch(/Round 1 27 Dec, 13:33 A test failed 9 passed, 2 failed .+ 19 min/);
    expect(text('card-check-rev-2')).toContain('Red because of another card');
    expect(text('card-check-rev-3')).toContain('All checks passed 11 passed');
    expect(text('card-check-develop')).toMatch(/develop 28 Dec, 04:33 All checks passed 34 passed .+ 41 min/);
  });

  it('opens what failed and says whether it passed in the repeats', () => {
    const { fixture, all } = shown(deliveredCardTests());
    const toggle = all('[data-testid="card-check-failures"]')[0];
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.click();
    fixture.detectChanges();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    const rows = all('[data-testid="card-failed-check"]').map(textOf);
    expect(rows[0]).toContain('Keeps_the_price_of_an_item Failed again in the repeats');
    expect(rows[1]).toContain('Waits_for_the_next_minute Passed in the repeats');
  });

  it('names the repair card that carried the change and the check that counts', () => {
    const view = deliveredCardTests();
    const { text, all } = shown({ ...view, develop: { ...view.develop, repairCard: 'DEMO-9' } });
    expect(text('card-check-repair').replace(' .', '.')).toBe(
      'This change reached develop through DEMO-9. The check that counts is the develop check of 28 Dec, 04:33.');
    expect(all('[data-testid="card-check-repair"] a')[0].getAttribute('href')).toBe('#/tasks/DEMO-9/tests');
  });

  it('shows missing values as a dash and a round that could not run', () => {
    const [round] = deliveredCardTests().rounds;
    const view = cardTests({
      rounds: [{ ...round, result: 'could-not-run', passed: null, failed: null, machine: null, durationSeconds: null, failedChecks: [] },
        { ...round, number: 2, attemptId: 'rev-2', result: null, failedChecks: [] }],
      develop: { ...cardTests().develop, state: 'waiting' },
    });
    const { text } = shown(view);
    expect(text('card-check-rev-1')).toMatch(/The check could not run – – –$/);
    expect(text('card-check-rev-2')).toMatch(/13:33 – 9 passed/);
    expect(text('card-check-waiting')).toBe('develop No check after the merge has finished yet.');
  });

  it('switches between new and all tests and links a readable test name to the Code tab', () => {
    const { fixture, all } = shown(deliveredCardTests());
    const files = () => all('[data-testid^="card-test-file-"]');
    expect(files()).toHaveLength(4);
    all('[data-testid="card-tests-all"]')[0].click();
    fixture.detectChanges();
    expect(files()).toHaveLength(6);
    files()[0].querySelector('button')!.click();
    files()[2].querySelector('button')!.click();
    fixture.detectChanges();
    const links = [...files()[0].querySelectorAll('a')];
    expect(links).toHaveLength(6);
    expect(links[0].textContent).toBe('Returns the cart of the user');
    expect(links[0].getAttribute('href')).toBe('#/tasks/DEMO-7/code');
    expect(files()[2].textContent).toContain('This card deleted the file.');
  });

  it('shows an unknown number of tests as a dash and never as zero', () => {
    const { fixture, all } = shown(cardTests({ delivery: 'ready',
      files: [{ path: 'a.Tests/HugeTests.cs', kind: 'server', state: 'too-large', newTests: null, tests: [] }] }));
    const row = all('[data-testid="card-test-file-a.Tests/HugeTests.cs"] button')[0];
    expect(row.textContent).toContain('–');
    row.click();
    fixture.detectChanges();
    expect(all('[data-testid="card-test-files"]')[0].textContent).toContain('The file is too large to read its tests.');
  });

  it('shows eight measured files, then all, and names the commit when it is older', () => {
    const { fixture, text, all } = shown(deliveredCardTests());
    const files = () => all('[data-testid="card-coverage-file"]');
    expect(files()).toHaveLength(8);
    expect(textOf(files()[0])).toMatch(/cart-part-1\.ts 25 % 180 4 of 16/);
    expect(text('card-coverage-older')).toBe('· measured at 1a2b3c4d on 27 Dec, 02:10, without this change');
    expect(text('card-coverage-more')).toBe('Show all 10');
    all('[data-testid="card-coverage-more"]')[0].click();
    fixture.detectChanges();
    expect(files()).toHaveLength(10);
  });

  it.each([
    ['no delivery', cardTests(), 'card-test-files-empty', 'This card has no delivery yet.'],
    ['missing commits', cardTests({ delivery: 'unavailable' }), 'card-test-coverage-empty', 'The commits of this card are no longer in the repository.'],
    ['no test file', cardTests({ delivery: 'ready' }), 'card-test-files-empty', 'This card changed no test file.'],
    ['no measurement', cardTests({ delivery: 'ready' }), 'card-test-coverage-empty', 'No coverage has been measured for this project yet.'],
    ['no measured file', cardTests({ delivery: 'ready', coverage: { ...cardTests().coverage, measured: true } }),
      'card-test-coverage-empty', 'None of the files this card changed has been measured yet.'],
    ['no review', cardTests({ delivery: 'ready' }), 'card-test-rounds-empty', 'No review has checked this card yet.'],
  ])('says in one sentence why a panel is empty: %s', (_, view, id, sentence) => {
    expect(shown(view).text(id)).toBe(sentence);
  });

  it('offers a retry after an error and keeps the rows when a refresh fails', () => {
    const { fixture, http, service, text, all } = setup();
    http.expectOne(url).flush('', { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    expect(text('card-tests-error')).toContain('could not be loaded');
    all('button')[0].click();
    http.expectOne(url).flush(deliveredCardTests());
    service.load('DEMO-7', 'Demo', '2');
    http.expectOne(url).flush('', { status: 500, statusText: 'Error' });
    fixture.detectChanges();
    expect(text('card-check-rev-1')).toContain('Round 1');
    expect(all('[role="alert"]')[0].textContent).toContain('this is the earlier state');
    service.load('DEMO-8', 'Demo', '2');
    expect(service.view()).toBeNull();
    http.expectOne('/api/tasks/DEMO-8/tests?project=Demo').flush(cardTests());
  });

  it('asks again while the server still reads the repository', () => {
    vi.useFakeTimers();
    try {
      const { http, service } = setup();
      http.expectOne(url).flush({ ...cardTests(), state: 'warming' }, { status: 202, statusText: 'Accepted' });
      expect(service.view()).toBeNull();
      vi.advanceTimersByTime(1_000);
      http.expectOne(url).flush(deliveredCardTests());
      expect(service.view()?.totals.tests).toBe(13);
    } finally { vi.useRealTimers(); }
  });
});

describe('card tests text', () => {
  it('writes names and durations as people read them', () => {
    expect(readableName('Keeps_the_price_')).toBe('Keeps the price');
    expect([durationText(null), durationText(51), durationText(8_760)]).toEqual(['–', '51 s', '2 h 26 min']);
  });
});
