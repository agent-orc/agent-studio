import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import response from '../../../../../../../../testdata/project-coverage.json';
import { FullCheckApi } from '../full-check-api';
import { CoverageTabComponent, type CoverageResponse } from './coverage-tab';

const complete = { ...response, state: 'complete', incompleteSuites: [] };
const totals = response.summary.totals;

async function show(data: CoverageResponse, commit = response.coverageCommit) {
  TestBed.configureTestingModule({
    imports: [CoverageTabComponent],
    providers: [FullCheckApi, provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(CoverageTabComponent);
  fixture.componentRef.setInput('projectName', 'My Project');
  fixture.componentRef.setInput('checkCommit', commit);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne('/api/projects/My%20Project/code-quality/coverage').flush(data);
  await fixture.whenStable();
  fixture.detectChanges();
  http.verify();
  return { fixture, http, host: fixture.nativeElement as HTMLElement };
}

describe('CoverageTabComponent', () => {
  it('names the suites scheduled for the measured project', async () => {
    const data = { ...complete, scheduledSuites: ['cart-unit', 'checkout-api'] };
    const { host } = await show(data);
    expect(host.querySelector('footer')?.textContent).toContain('Scheduled suites: cart-unit, checkout-api.');
  });

  it('explains when an older measurement lacks suite names', async () => {
    const { host } = await show({ ...complete, scheduledSuites: [] });
    expect(host.querySelector('footer')?.textContent).toContain('Suite names were not recorded.');
  });

  it('renders the incomplete HTTP response checked by CodeQualityEndpointsTests', async () => {
    const { host } = await show(response);
    expect(host.textContent).toContain('Incomplete coverage');
    expect(host.querySelector('footer')?.textContent).toContain('Scheduled suites: cart-unit, runner-coverage.');
    expect(host.querySelector('[role="status"]')?.textContent).toContain('Missing suites: runner-coverage.');
    expect(host.textContent).toContain('1 file not measured');
    expect(host.textContent).toContain('Deploy 10');
    expect(host.textContent).toContain('Cart');
    expect(host.textContent).toContain('New file');
    expect(host.textContent).toContain('backend/Features/Cart/A.cs');
    expect(host.textContent).toContain('11111111');
    expect(host.textContent).toContain('2026');
    expect(host.querySelector('.stage')?.textContent).toContain('2');
    expect(host.querySelector('tbody')?.textContent).toContain('Backend');
    expect(host.querySelector('tbody')?.textContent).toContain('9.1 %');
    expect(host.querySelectorAll('tbody .share')).toHaveLength(5);
  });

  it('shows all four shares and open counts, including a real measured zero', async () => {
    const { host } = await show(complete);
    expect(host.textContent).not.toContain('Incomplete coverage');
    expect(host.textContent).not.toContain('last full check');
    const metrics = Array.from(host.querySelectorAll('.figures > div'), cell => cell.textContent?.replace(/\s+/g, ' '));
    for (const [i, share] of ['40.9 %', '60 %', '66.7 %', '9.1 %'].entries()) {
      expect(metrics[i]).toContain(share);
      expect(metrics[i]).toContain([13, 2, 1, 10][i] + ' open');
    }
    expect(host.querySelectorAll('table')[1].textContent).toContain('0 %');
  });

  it('puts Other parts last and keeps the file list empty for an incompatible base', async () => {
    const summary = { ...complete.summary, totals: { ...totals, changedLines: null } };
    const { host } = await show({ ...complete, summary, changedFiles: [],
      parts: [{ name: 'Other parts', summary }, { name: 'Runner', summary }] });
    expect(host.querySelector('tbody tr:last-child')?.textContent).toContain('Other parts');
    expect(host.textContent).toContain('different commits or bases');
    expect(host.textContent).not.toContain('Deploy 10');
  });

  it('identifies the commit of a different full check', async () => {
    const { host } = await show(complete, 'beefdead123');
    expect(host.textContent).toContain('last full check');
    expect(host.textContent).toContain('beefdead');
  });

  it('leaves changed lines unmeasured without a base, including in the part grid', async () => {
    const summary = { ...complete.summary, totals: { ...totals, changedLines: null } };
    const { host } = await show({ ...complete, baseCommit: null, baseLabel: null, summary,
      parts: [{ name: 'Other parts', summary }], changedFiles: [] });
    expect(host.querySelector('.figures > div:last-child')?.textContent).toContain('Not measured');
    expect(host.querySelector('tbody')?.textContent).toContain('Not measured');
    expect(host.textContent).toContain('no base');
    expect(host.textContent).not.toContain('since');
  });

  it('never displays zero percent for a zero denominator', async () => {
    const empty = { covered: 0, total: 0, open: 0 };
    const summary = { ...complete.summary, totals: { lines: empty, branches: empty, methods: empty, changedLines: empty } };
    const { host } = await show({ ...complete, summary, parts: [{ name: 'Other parts', summary }],
      changedFiles: [], openBranchesByFeature: [] });
    expect(host.querySelector('.figures')?.textContent).not.toContain('0 %');
    expect(host.querySelector('tbody')?.textContent).not.toContain('0 %');
    expect(host.textContent).toContain('Not measured');
  });

  it('retains the first ten rows on expansion and resets the disclosure for another project', async () => {
    const changedFiles = Array.from({ length: 11 }, (_, i) =>
      ({ ...response.changedFiles[0], path: 'Folder/File' + i + '.cs' }));
    const { host, fixture, http } = await show({ ...complete, changedFiles });
    const rows = () => host.querySelectorAll('#coverage-changed-files tbody tr');
    const button = host.querySelector<HTMLButtonElement>('button[aria-controls="coverage-changed-files"]')!;
    const first = rows()[0];
    expect(rows()).toHaveLength(10);
    expect(button.getAttribute('aria-expanded')).toBe('false');
    button.click();
    fixture.detectChanges();
    expect(rows()).toHaveLength(11);
    expect(rows()[0]).toBe(first);
    expect(button.getAttribute('aria-expanded')).toBe('true');

    fixture.componentRef.setInput('projectName', 'Another project');
    fixture.detectChanges();
    http.expectOne('/api/projects/Another%20project/code-quality/coverage').flush({
      ...complete, changedFiles, scheduledSuites: ['inventory'],
    });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.querySelector('footer')?.textContent).toContain('Scheduled suites: inventory.');
    expect(host.querySelector('footer')?.textContent).not.toContain('cart-unit');
    expect(rows()).toHaveLength(10);
    expect(host.querySelector('button[aria-expanded]')?.getAttribute('aria-expanded')).toBe('false');
    http.verify();
  });

  it('explains the scheduled run before the first measurement', async () => {
    const { host } = await show({ ...complete, measured: false, state: 'unmeasured', summary: null,
      measuredAtUtc: null, coverageCommit: null, parts: [], changedFiles: [], openBranchesByFeature: [] });
    expect(host.textContent).toContain('scheduled coverage run');
    expect(host.querySelector('table')).toBeNull();
    expect(host.textContent).not.toContain('0 %');
  });
});
