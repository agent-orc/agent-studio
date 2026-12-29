import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe as describeCheck, duration, verdict, type Summary } from './full-checks';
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
