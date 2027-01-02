import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import findings from '../../../../../../../testdata/full-check-findings.json';
import { describe as describeCheck, duration, verdict, type Findings, type Summary } from './full-checks';
import { ProjectTestRunsPanelComponent } from './project-test-runs-panel';

const row: Summary = {
  check: { runId: 'run', commit: 'abc123456', trigger: 'gate', startedAtUtc: '2026-12-01T10:00:00Z',
    finishedAtUtc: '2026-12-01T10:02:12Z', finished: true, stages: [] },
  total: 1301, redCount: 0, suiteCount: 2, missingSuites: 0,
};

describe('ProjectTestRunsPanelComponent', () => {
  it('distinguishes a pass, failures, interruption and missing evidence', () => {
    expect(verdict(row).label).toBe('Passed');
    expect(verdict({ ...row, redCount: 3 }).label).toBe('3 red');
    expect(verdict({ ...row, missingSuites: 1 }).label).toBe('Incomplete results');
    expect(verdict({ ...row, check: { ...row.check, finished: false } }).label).toBe('Interrupted');
    expect(describeCheck(row)).toContain('1,301 tests in 2 min 12 s on abc12345');
    expect(describeCheck({ ...row, redCount: 2 })).toContain('2 of 1,301 tests');
    expect(verdict({ ...row, total: 0 }).tone).toBe('neutral');
    expect(duration(null)).toBe('Unknown');
    expect(duration(0)).toBe('0 ms');
  });

  it('renders the findings endpoint response and sends its test id when creating a card', async () => {
    TestBed.configureTestingModule({ imports: [ProjectTestRunsPanelComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ProjectTestRunsPanelComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.componentInstance.route.set({ ...fixture.componentInstance.route(), view: 'red' });
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    const root = '/api/projects/demo/test-runs';
    http.expectOne(req => req.url === root + '/checks').flush({ items: [row], total: 1, page: 1, pageSize: 200 });
    http.expectOne(root + '/findings').flush(findings satisfies Findings);
    await fixture.whenStable();
    fixture.detectChanges();

    const host: HTMLElement = fixture.nativeElement;
    expect(host.textContent).toContain('Demo.case');
    expect(host.textContent).toContain('tests · 1 red');
    expect(host.textContent).toContain('Missing row');
    expect(host.textContent).toContain('Not decided');
    expect(host.querySelector('[role="img"]')?.getAttribute('aria-label')).toContain('failed');
    const actions = Array.from(host.querySelectorAll('button'));
    const labels = actions.map(button => button.textContent?.trim());
    expect(labels).toEqual(expect.arrayContaining(['Take it', 'Record the cause', 'Create card', 'Mute for a week']));
    actions[labels.indexOf('Create card')].click();
    const request = http.expectOne(root + '/findings/1');
    expect(request.request.method).toBe('POST');
    expect(request.request.body.action).toBe('card');
    request.flush({ takenBy: null, cause: null, card: 'repair' });
    fixture.detectChanges();
    const linked = { ...findings.items[0], card: 'FIX-1', cardTitle: 'Repair Demo.case' };
    http.expectOne(root + '/findings').flush({ ...findings, items: [linked] } satisfies Findings);
    await fixture.whenStable();
    fixture.detectChanges();
    const card = host.querySelector<HTMLAnchorElement>(`a[href="#/tasks/${linked.card}"]`)!;
    expect(card.textContent?.trim()).toBe(linked.card);
    card.focus();
    await vi.waitFor(() => {
      const description = card.getAttribute('aria-describedby');
      expect(description && document.getElementById(description)?.textContent).toBe(linked.cardTitle);
    });
    card.blur();
    expect(card.hasAttribute('aria-describedby')).toBe(false);
    expect(host.textContent).not.toContain('Create card');
    http.verify();
  });

  it('reads the project history and shows the first-check explanation before a run exists', async () => {
    TestBed.configureTestingModule({ imports: [ProjectTestRunsPanelComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ProjectTestRunsPanelComponent);
    fixture.componentRef.setInput('projectName', 'North Wind');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(req => req.url === '/api/projects/North%20Wind/test-runs/checks').flush({ items: [], total: 0 });
    http.expectOne('/api/projects/North%20Wind/test-runs/findings').flush({ items: [], canWrite: false, suites: [] });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('The first full check fills this page.');
    http.verify();
  });
});
