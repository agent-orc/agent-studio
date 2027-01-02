import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import type { OperatorAttentionItem, PendingRelease } from '../../models/operator-attention.model';
import { OperatorAttentionService } from '../../services/operator-attention.service';
import { PendingReleaseComponent } from './pending-release';

const at = '2026-12-26T09:00:00Z'; // fixed-date: test fixture
const RELEASE_URL = '/api/tasks/lib-1/release';

function item(overrides: Partial<PendingRelease> = {}): OperatorAttentionItem {
  return {
    id: 'release.pending|alpha|LIB-1|', type: 'release.pending', project: 'alpha', cardKey: 'LIB-1', cards: ['LIB-1'],
    title: 'Library', reason: 'LIB-1 is finished but not released.', observedAt: at, suggestedOperations: [],
    pendingRelease: {
      jobId: 'lib-1', watchPath: '/alpha', summary: 'New store.', waitingCount: 3, freedCount: 2, readyCount: 1, canRelease: true,
      waitingCards: [
        { key: 'APP-1', title: 'Consumer', project: 'alpha', state: '2-ready', waitingSince: at, freed: true },
        { key: 'APP-2', title: 'Second', project: 'beta', state: '0-backlog', waitingSince: at, freed: false },
      ], ...overrides,
    },
  };
}

describe('PendingReleaseComponent', () => {
  function render(row: OperatorAttentionItem) {
    const references = { openCreatedTask: vi.fn(), openReferenceOrNotify: vi.fn() };
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(),
      { provide: TaskReferenceNavigationService, useValue: references }] });
    const http = TestBed.inject(HttpTestingController);
    const attention = TestBed.inject(OperatorAttentionService);
    attention.refresh();
    http.expectOne('/api/operator/attention').flush({ items: [row], count: 1 });
    const fixture = TestBed.createComponent(PendingReleaseComponent);
    fixture.componentRef.setInput('item', row);
    fixture.componentRef.setInput('release', row.pendingRelease);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const button = (id: string) => host.querySelector<HTMLButtonElement>(`[data-testid="${id}"]`);
    const put = () => http.expectOne(request => request.method === 'PUT' && request.url.endsWith(RELEASE_URL));
    return { fixture, host, http, attention, references, button, put };
  }

  it('shows what waits, including work in projects the reader cannot see', () => {
    const { host, references, button } = render(item());
    expect(host.querySelector('[data-testid="pending-release-summary"]')?.textContent).toBe('New store.');
    expect(host.querySelector('[data-testid="pending-release-freed"]')?.textContent).toBe('2 cards');
    const cards = Array.from(host.querySelectorAll('[data-testid="pending-release-waiting-card"]'), row => row.textContent);
    expect(cards[0]).toContain('APP-1');
    expect(cards[0]).toContain('Consumer');
    expect(cards[1]).toContain('beta · also waits for another release');
    expect(host.textContent).toContain('1 more in projects you cannot see');
    button('pending-release-open-card')!.click();
    expect(references.openCreatedTask).toHaveBeenCalledExactlyOnceWith('/alpha', 'lib-1');
  });

  it('names the condition that holds the automatic release only when the server sends one', () => {
    const { fixture, host } = render(item());
    const hold = () => host.querySelector('[data-testid="pending-release-policy-hold"]')?.textContent;
    expect(hold()).toBeUndefined();
    fixture.componentRef.setInput('release', { ...item().pendingRelease, policyHold: 'No full check is recorded for production commit 0b353f4845.' });
    fixture.detectChanges();
    expect(hold()).toBe('Not released automatically: No full check is recorded for production commit 0b353f4845.');
  });

  it('releases the finished card, drops the item and ignores a read that began before', async () => {
    const { fixture, http, attention, button, put } = render(item());
    const released = vi.fn();
    fixture.componentInstance.released.subscribe(released);
    attention.refresh();
    const before = http.expectOne('/api/operator/attention');
    button('pending-release-confirm')!.click();
    const write = put();
    expect(write.request.body).toEqual({ released: true });
    expect(write.request.params.get('watchPath') ?? write.request.urlWithParams).toContain('alpha');
    write.flush({ released: true });
    await fixture.whenStable();
    expect(released).toHaveBeenCalledOnce();
    expect(attention.count()).toBe(0);
    before.flush({ items: [item()], count: 1 });
    expect(attention.count()).toBe(0);
    http.expectOne('/api/operator/attention').flush({ items: [], count: 0 });
    expect(attention.count()).toBe(0);
  });

  it('keeps the item and shows the reason when the call is refused', async () => {
    const { fixture, host, attention, button, put } = render(item());
    button('pending-release-confirm')!.click();
    put().flush({ error: 'permission-denied', message: 'Approval right missing.' }, { status: 403, statusText: 'Forbidden' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(host.querySelector('[role=alert]')?.textContent).toBe('Approval right missing.');
    expect(attention.count()).toBe(1);
    expect(button('pending-release-confirm')!.disabled).toBe(false);
  });

  it('offers no release to a person without the right and says why', () => {
    const { host, button } = render(item({ canRelease: false }));
    expect(button('pending-release-confirm')).toBeNull();
    expect(host.querySelector('[data-testid="pending-release-refusal"]')?.textContent).toContain('You cannot release this card.');
    expect(button('pending-release-open-card')).not.toBeNull();
  });
});
