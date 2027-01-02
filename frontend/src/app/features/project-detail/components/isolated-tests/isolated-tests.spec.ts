import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AuthService, type AuthStatus } from '../../../../services/auth.service';
import { IsolatedTestsComponent } from './isolated-tests';

describe('IsolatedTestsComponent', () => {
  beforeEach(() => TestBed.configureTestingModule({
    imports: [IsolatedTestsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  }));

  it('ignores an older project response and emits the owning card', async () => {
    const fixture = TestBed.createComponent(IsolatedTestsComponent);
    fixture.componentRef.setInput('projectName', 'old');
    fixture.detectChanges();
    const requests = TestBed.inject(HttpTestingController);
    const older = requests.expectOne('/api/projects/old/test-quarantines');
    fixture.componentRef.setInput('projectName', 'new');
    fixture.detectChanges();
    requests.expectOne('/api/projects/new/test-quarantines').flush([{
      id: 'new', test: 'NewTests.Fails', kind: 'held', card: 'AGT-1', coveringFolders: ['runner'],
      expiresAtUtc: new Date(Date.now() + 3600000).toISOString(),
    }]);
    older.flush([]);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.textContent).toContain('NewTests.Fails');
    const cards: string[] = [];
    fixture.componentInstance.openCard.subscribe(card => cards.push(card));
    host.querySelector<HTMLAnchorElement>('a')!.click();
    expect(cards).toEqual(['AGT-1']);
    requests.verify();
    fixture.destroy();
  });

  const url = '/api/projects/demo/test-quarantines';
  const expiresAtUtc = new Date(Date.now() + 3600000).toISOString();
  const held = { id: 'held', test: 'NightlyTests.Fails', kind: 'held', card: 'AGT-1', coveringFolders: ['runner'], expiresAtUtc,
    repairCard: { key: 'AGT-1', lane: '6-completed' }, waitingCards: [{ key: 'AGT-2' }, { key: 'AGT-3' }] };
  const reportOnly = { ...held, id: 'report', test: 'FlakyTests.Fails', kind: 'report-only', repairCard: null, waitingCards: [] };

  async function render(role: 'owner' | 'operator', entries: object[] = [held, reportOnly]) {
    TestBed.inject(AuthService).status.set({ profile: 'networked', authenticated: true, bootstrapRequired: false,
      user: { id: role, username: role, displayName: role, role, projects: [], disabled: false, mustChangePassword: false,
        hasFactor: true, hasPasskey: false } } as AuthStatus);
    const fixture = TestBed.createComponent(IsolatedTestsComponent);
    fixture.componentRef.setInput('projectName', 'demo');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush(entries);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const get = <T extends HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
    const open = async () => { get('end-hold')!.click(); await fixture.whenStable(); };
    const write = async (text: string) => {
      const field = get<HTMLTextAreaElement>('end-hold-reason')!;
      field.value = text;
      field.dispatchEvent(new Event('input'));
      await fixture.whenStable();
    };
    return { fixture, http, host, get, open, write };
  }

  it('offers the action to an Owner on the held row only', async () => {
    const { host, fixture } = await render('owner');
    const rows = host.querySelectorAll('[data-testid="isolated-test-row"]');
    expect(rows[0].querySelector('[data-testid="end-hold"]')).not.toBeNull();
    expect(rows[1].querySelector('[data-testid="end-hold"]')).toBeNull();
    fixture.destroy();
  });

  it('offers no action to a member without Owner rights', async () => {
    const { host, get, fixture } = await render('operator');
    expect(host.querySelectorAll('[data-testid="isolated-test-row"]')).toHaveLength(2);
    expect(get('end-hold')).toBeNull();
    fixture.destroy();
  });

  it('names the repair lane and the waiting cards, and sends nothing for an empty reason', async () => {
    const { get, open, write, http, fixture } = await render('owner');
    await open();
    expect(get('end-hold-form')!.textContent).toContain('NightlyTests.Fails');
    expect(get('end-hold-repair-lane')!.textContent).toBe('Accepted');
    expect(get('end-hold-waiting')!.textContent).toMatch(/2\s*AGT-2\s*AGT-3/);
    await write('   ');
    expect(get<HTMLButtonElement>('end-hold-confirm')!.disabled).toBe(true);
    get('end-hold-form')!.dispatchEvent(new Event('submit'));
    http.expectNone(url + '/held/lift');
    fixture.destroy();
  });

  it('shows a refusal in the form, then removes the row and names the test', async () => {
    const { get, open, write, http, host, fixture } = await render('owner');
    await open();
    await write(' The repair is integrated. ');
    get('end-hold-confirm')!.click();
    const refused = http.expectOne(url + '/held/lift');
    expect(refused.request.body).toEqual({ reason: 'The repair is integrated.' });
    refused.flush({ error: 'Evidence must name the last two covering receipts.' }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(get('end-hold-error')!.textContent).toContain('Evidence must name the last two covering receipts.');
    expect(get<HTMLTextAreaElement>('end-hold-reason')!.value).toBe(' The repair is integrated. ');

    get('end-hold-confirm')!.click();
    // A list read that started before the hold ended must not bring the row back.
    fixture.componentInstance.load('demo', false);
    const stale = http.expectOne(url);
    http.expectOne(url + '/held/lift').flush({});
    const fresh = http.match(url).at(-1)!;
    stale.flush([held, reportOnly]);
    await fixture.whenStable();
    expect(host.querySelectorAll('[data-testid="isolated-test-row"]')).toHaveLength(1);
    expect(get('hold-ended')!.textContent).toContain('NightlyTests.Fails');
    fresh.flush([{ ...held, liftedAtUtc: expiresAtUtc }, reportOnly]);
    await fixture.whenStable();
    expect(host.querySelectorAll('[data-testid="isolated-test-row"]')).toHaveLength(1);
    fixture.destroy();
  });

  it('keeps an open form when a background refresh fails', async () => {
    const { get, open, write, http, host, fixture } = await render('owner');
    await open();
    await write('Draft');
    fixture.componentInstance.load('demo', false);
    http.expectOne(url).flush(null, { status: 503, statusText: 'Unavailable' });
    await fixture.whenStable();
    expect(host.querySelector('[role=alert]')!.textContent).toContain('could not be refreshed');
    expect(get<HTMLTextAreaElement>('end-hold-reason')!.value).toBe('Draft');
    fixture.destroy();
  });
});
