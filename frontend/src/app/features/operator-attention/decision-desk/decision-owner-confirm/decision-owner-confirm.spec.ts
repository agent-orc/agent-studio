import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting, type TestRequest } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { sessionSecurityInterceptor } from '../../../../services/session-security.interceptor';
import type { OperatorAttentionItem } from '../../models/operator-attention.model';
import type { WaitingRow } from '../decision-waiting';
import { DecisionOwnerConfirmComponent } from './decision-owner-confirm';

const at = '2026-12-26T09:00:00Z'; // fixed-date: test fixture
const DEVELOP = 'The review failed because develop was red at that time, not because of this card.';
const DETAIL = '/api/operator/attention/detail';

function row(key: string): WaitingRow {
  const item: OperatorAttentionItem = {
    id: `human-review.ready|alpha|${key}`, type: 'human-review.ready', project: 'alpha', cardKey: key, cards: [key], title: `Deliver ${key}`,
    reason: 'Waiting.', observedAt: at, suggestedOperations: [],
    ownerAcceptance: { codes: ['evidence-red'], sentence: DEVELOP, selectable: true },
  };
  return { id: item.id, key, project: 'alpha', title: item.title!, reason: '', plainReason: '', since: at,
    decision: { item, title: item.title!, blocked: null } as unknown as WaitingRow['decision'] };
}

function detail(key: string, ...actions: string[]) {
  return {
    occurrenceId: `human-review.ready|alpha|${key}`, subjectKind: 'card', subjectKey: key, project: 'alpha', revision: `r-${key}`, evidence: [],
    permittedActions: actions.map(id => ({ id, requiresReason: true, owner: { label: '', href: '' } })),
    delivery: { cardRevision: `c-${key}`, stop: { code: 'publication', reason: 'Its publication has no gate proof.' } },
  };
}

const applied = { id: 'receipt', status: 'applied', intent: {}, evidence: [] };

describe('DecisionOwnerConfirmComponent', () => {
  let fixture: ComponentFixture<DecisionOwnerConfirmComponent>;
  let http: HttpTestingController;
  const settled = vi.fn();

  beforeEach(() => {
    settled.mockReset();
    TestBed.configureTestingModule({ providers: [provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  async function open(...cards: [string, ...string[]][]): Promise<void> {
    fixture = TestBed.createComponent(DecisionOwnerConfirmComponent);
    fixture.componentRef.setInput('rows', cards.map(([key]) => row(key)));
    fixture.componentInstance.settled.subscribe(settled);
    fixture.detectChanges();
    for (const [key, ...actions] of cards)
      http.expectOne(request => request.url === DETAIL && request.body.subjectKey === key).flush(detail(key, ...actions));
    await shows(() => expect(find('owner-confirm')!.textContent).not.toContain('Checking whether'));
  }

  /** The answers of the server settle in promises, which the fixture does not track. */
  const shows = (check: () => void): Promise<void> => vi.waitFor(async () => {
    await fixture.whenStable();
    check();
  });

  const accept = (key: string, action = 'accept-with-reason'): Promise<TestRequest> =>
    vi.waitFor(() => http.expectOne(`/api/operator/attention/alpha/cards/${key}/${action}`));
  const find = (id: string) => document.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const outcomes = () => [...document.querySelectorAll<HTMLElement>('[data-testid="decision-batch-outcome"]')]
    .map(entry => [entry.dataset['outcome'], entry.textContent!.replace(/\s+/g, ' ').trim()] as const);

  const submit = () => find('owner-confirm-submit')!.click();
  const answered = (outcome: string, count: number) =>
    shows(() => expect(outcomes().filter(([kind]) => kind === outcome)).toHaveLength(count));

  it('accepts two of three cards and shows the reason of the refused one', async () => {
    await open(['A-1', 'accept-with-reason'], ['A-2', 'accept-with-reason'], ['A-3', 'accept']);
    expect(find('owner-confirm')!.textContent).toContain('Accept 3 cards');
    expect(find('owner-confirm')!.textContent).toContain(DEVELOP);
    submit();
    const first = await accept('A-1');
    expect(first.request.headers.get('If-Match')).toBe('c-A-1');
    expect(first.request.body).toMatchObject({ revision: 'r-A-1', reason: `Accepted by the Owner. ${DEVELOP}` });
    first.flush(applied);
    (await accept('A-2')).flush({ ...applied, status: 'refused', failure: { error: 'gate', message: 'The gate report is missing.' } }, { status: 409, statusText: 'Conflict' });
    (await accept('A-3', 'accept')).flush(applied);
    await answered('applied', 2);
    await shows(() => expect(find('owner-confirm-summary')).not.toBeNull());
    expect(outcomes().map(([kind]) => kind)).toEqual(['applied', 'failed', 'applied']);
    expect(outcomes()[1][1]).toContain('The gate report is missing.');
    expect(find('owner-confirm-summary')!.textContent).toBe('2 of 3 cards accepted.');
    expect(settled).toHaveBeenCalledTimes(1);
    http.verify();
  });

  it('never submits a card the server does not permit', async () => {
    await open(['A-1', 'send-back']);
    expect(outcomes()).toEqual([['failed', expect.stringContaining('Its publication has no gate proof.')]]);
    expect(find('owner-confirm-submit')).toBeNull();
    http.verify();
  });

  it('does not call a card refused that could not be read, or that is gone', async () => {
    fixture = TestBed.createComponent(DecisionOwnerConfirmComponent);
    fixture.componentRef.setInput('rows', [row('A-1'), row('A-2')]);
    fixture.detectChanges();
    const read = (key: string) => http.expectOne(request => request.url === DETAIL && request.body.subjectKey === key);
    read('A-1').flush({}, { status: 503, statusText: 'Unavailable' });
    read('A-2').flush({}, { status: 404, statusText: 'Not found' });
    await answered('not-run', 1);
    await answered('skipped', 1);
    expect(find('owner-confirm')!.textContent).toContain('Acceptance result');
    expect(find('owner-confirm-submit')).toBeNull();
    http.verify();
  });

  it('sends one answer when the Owner confirms twice before the response', async () => {
    await open(['A-1', 'accept-with-reason']);
    submit();
    submit();
    const request = await accept('A-1');
    request.flush(applied);
    await answered('applied', 1);
    expect(settled).toHaveBeenCalledOnce();
    http.verify();
  });

  it('drops the second factor for the old reason when the Owner edits the answer', async () => {
    await open(['A-1', 'accept-with-reason']);
    submit();
    (await accept('A-1')).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await shows(() => expect(find('owner-confirm-factor')).not.toBeNull());
    const input = document.querySelector<HTMLInputElement>('[data-testid="decision-batch-member"] input')!;
    input.value = 'Verified the delivery in person.';
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(find('owner-confirm-factor')).toBeNull();
    submit();
    const revised = await accept('A-1');
    expect(revised.request.body.reason).toBe(input.value);
    revised.flush(applied);
    await answered('applied', 1);
    http.verify();
  });

  it('keeps the open cards for the second factor and sends them after it', async () => {
    await open(['A-1', 'accept-with-reason'], ['A-2', 'accept-with-reason']);
    submit();
    const refused = await accept('A-1');
    refused.flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
    await shows(() => expect(find('owner-confirm-factor')).not.toBeNull());
    expect(find('step-up-action')?.textContent).toBe('You confirm: accept card A-1.');
    expect(outcomes()).toEqual([]);
    expect(settled).not.toHaveBeenCalled();
    http.verify();
    fixture.debugElement.query(node => node.name === 'app-owner-step-up').triggerEventHandler('verified');
    const again = await accept('A-1');
    // The confirmation admits exactly the refused request.
    expect(again.request.body).toEqual(refused.request.body);
    again.flush(applied);
    (await accept('A-2')).flush(applied);
    await answered('applied', 2);
  });

  it('repeats a lost response with the same key and names a changed card', async () => {
    await open(['A-1', 'accept-with-reason'], ['A-2', 'accept-with-reason']);
    submit();
    const lost = await accept('A-1');
    lost.error(new ProgressEvent('error'), { status: 0 });
    const again = await accept('A-1');
    expect(again.request.body.idempotencyKey).toBe(lost.request.body.idempotencyKey);
    again.flush(applied);
    (await accept('A-2')).flush({ error: 'stale-decision-evidence' }, { status: 412, statusText: 'Precondition failed' });
    await answered('skipped', 1);
    expect(settled).toHaveBeenCalledTimes(1);
    expect(outcomes()[1][1]).toContain('Nothing was applied.');
  });

  it('asks for a written reason', async () => {
    await open(['A-1', 'accept-with-reason']);
    const input = document.querySelector<HTMLInputElement>('[data-testid="decision-batch-member"] input')!;
    input.value = 'ok';
    input.dispatchEvent(new Event('input'));
    submit();
    await shows(() => expect(find('owner-confirm')!.querySelector('[role="alert"]')?.textContent).toContain('at least 8 characters'));
    http.verify();
  });
});
