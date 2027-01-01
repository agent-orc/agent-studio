import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TeamMemberRunLineComponent } from './team-member-run-line';
import { runLine, type TeamMemberLatestRun } from './team-member-run-line.model';

const root = '/api/workspaces/team/team-members/mira';
const run = (state: NonNullable<TeamMemberLatestRun['run']>['state'], extra = {}): TeamMemberLatestRun =>
  ({ refusal: null, run: { state, plannedAtUtc: '2026-12-27T10:00:00Z', ...extra } });

describe('TeamMemberRunLineComponent', () => {
  function render() {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamMemberRunLineComponent);
    fixture.componentRef.setInput('workspaceId', 'team');
    fixture.componentRef.setInput('memberId', 'mira');
    fixture.detectChanges();
    return { fixture, line: fixture.componentInstance, http: TestBed.inject(HttpTestingController),
      text: () => { fixture.detectChanges(); return (fixture.nativeElement as HTMLElement).textContent?.trim(); } };
  }
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); });

  it('follows an accepted request every five seconds until the run ends', async () => {
    const { line, http, text } = render();
    http.expectOne(`${root}/latest-run`).flush({ refusal: null, run: null });
    expect(text()).toBe('');
    const request = line.request();
    http.expectOne(`${root}/run-now`).flush({ state: 'planned', requestedAtUtc: '2026-12-27T10:00:00Z' }, { status: 202, statusText: 'Accepted' });
    await request;
    expect(text()).toBe('Planned');
    vi.advanceTimersByTime(5_000);
    http.expectOne(`${root}/latest-run`).flush(run('running', { host: 'Build host 1' }));
    expect(text()).toBe('Runs on Build host 1');
    vi.advanceTimersByTime(5_000);
    http.expectOne(`${root}/latest-run`).error(new ProgressEvent('offline'));
    expect(text()).toBe('Runs on Build host 1');
    vi.advanceTimersByTime(5_000);
    http.expectOne(`${root}/latest-run`).flush(run('completed', { reportTitle: 'Security report' }));
    expect(text()).toBe('Done: Security report');
    vi.advanceTimersByTime(30_000);
    http.verify();
  });

  it('shows the sentence of a refusal without its code, and passes other failures on', async () => {
    const { line, http, text } = render();
    const failed = vi.fn(); line.failed.subscribe(failed);
    http.expectOne(`${root}/latest-run`).flush({ refusal: null, run: null });
    let request = line.request();
    http.expectOne(`${root}/run-now`).flush({ reason: 'grant-not-live', reasonText: 'The permission of this member has ended.' },
      { status: 409, statusText: 'Conflict' });
    await request;
    expect(text()).toBe('The permission of this member has ended.');
    expect(failed).not.toHaveBeenCalled();
    request = line.request();
    http.expectOne(`${root}/run-now`).flush({}, { status: 500, statusText: 'Error' });
    await request;
    expect(failed).toHaveBeenCalledOnce();
    expect(line.requesting()).toBe(false);
  });

  it('shows the result of an open session after a refusal', async () => {
    const { line, http, text } = render();
    http.expectOne(`${root}/latest-run`).flush(run('running'));
    const request = line.request();
    http.expectOne(`${root}/run-now`).flush({ reason: 'team-member-allowance-exhausted', reasonText: 'The sessions of this week are used up.' },
      { status: 409, statusText: 'Conflict' });
    await request;
    vi.advanceTimersByTime(5_000);
    http.expectOne(`${root}/latest-run`).flush(run('running'));
    expect(text()).toBe('The sessions of this week are used up.');
    vi.advanceTimersByTime(5_000);
    http.expectOne(`${root}/latest-run`).flush(run('completed', { reportTitle: 'Security report' }));
    expect(text()).toBe('Done: Security report');
  });

  it('blocks a role without sessions and stops asking when it is destroyed', () => {
    const { fixture, line, http, text } = render();
    http.expectOne(`${root}/latest-run`).flush({ ...run('planned'),
      refusal: { reason: 'role-without-sessions', reasonText: 'This role works on request only. It has no sessions of its own.' } });
    expect(line.blocked()).toBe(true);
    expect(text()).toBe('This role works on request only. It has no sessions of its own.');
    fixture.destroy();
    vi.advanceTimersByTime(10_000);
    http.verify();
  });
});

describe('runLine', () => {
  const words = (latest: TeamMemberLatestRun | null) => runLine(latest, null, () => '10:04')?.label;
  it('names each state', () => {
    expect(words(run('waiting', { reasonText: 'Cards in Ready go first.' }))).toBe('Waits: Cards in Ready go first.');
    expect(words(run('running', { host: 'Host 1', startedAtUtc: 'x' }))).toBe('Runs on Host 1 since 10:04');
    expect(words(run('failed', { reasonText: 'The answer had the wrong format.' }))).toBe('Failed: The answer had the wrong format.');
    expect(words({ refusal: { reason: 'member-not-running', reasonText: 'This member is paused or deactivated.' }, run: null }))
      .toBe('This member is paused or deactivated.');
    expect(words(null)).toBeUndefined();
  });
});
