import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { sessionSecurityInterceptor } from '../../../../services/session-security.interceptor';
import { OperatorBatchSheetComponent } from './operator-batch-sheet';
import { OperatorBatchesService } from '../../services/operator-batches.service';
import type { OperatorBatch } from '../../models/operator-batch.model';

describe('Operator batch sheet', () => {
  it('selects qualifying items by default and sends only the Owner selection', async () => {
    const batch: OperatorBatch = { id: 'opb_test', actor: 'operator-agent:ops/session:s1', class: 'cards.accept-override',
      instructionSource: 'owner-chat', expiresAt: '2026-11-28T12:00:00Z', state: 'pending',
      items: [0, 1, 2].map(index => ({ index, title: `Card ${index}`, request: { card: `TEST-${index}`, project: 'demo',
        targetLane: '6-completed', reason: 'Owner asked' }, reservation: 'Naming concern', refusal: index === 2 ? 'Review missing' : null,
      state: 'pending', resultReason: null })) };
    const service = { batches: signal([batch]), busy: signal(false), error: signal(null), stepUp: signal(null),
      load: vi.fn(() => Promise.resolve()), target: OperatorBatchesService.prototype.target, decide: vi.fn(async () => true) };
    TestBed.configureTestingModule({ imports: [OperatorBatchSheetComponent], providers: [provideHttpClient(),
      provideHttpClientTesting(), provideRouter([]), { provide: OperatorBatchesService, useValue: service }] });
    const fixture = TestBed.createComponent(OperatorBatchSheetComponent);
    fixture.componentInstance.open(batch);
    fixture.detectChanges();
    const inputs = [...document.querySelectorAll('[data-testid=operator-batch-sheet] .batch-sheet__items input[type=checkbox]')] as HTMLInputElement[];
    expect(inputs.map(input => input.checked)).toEqual([true, true, false]);
    expect(inputs[2].disabled).toBe(true);
    const link = document.querySelector('[data-testid=operator-batch-sheet] a') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toContain('#/tasks/TEST-0');
    expect(link.target).toBe('_blank');
    inputs[1].click();
    await fixture.componentInstance.decide(true);
    expect(service.decide).toHaveBeenCalledExactlyOnceWith({
      action: 'operator-batch.decide', method: 'POST', url: '/api/auth/iam/operator-batches/opb_test/decide', body: { selected: [0], approve: true },
      sentence: 'You confirm: run 1 item of this batch by operator-agent:ops/session:s1.',
    });
    window.history.replaceState(null, '', '#/workspace/settings/access?batch=opb_test');
    fixture.componentInstance.close();
    expect(window.location.hash).toBe('#/workspace/settings/access');
    expect(fixture.componentInstance.focused()).toBeNull();
    expect(fixture.componentInstance.selected().size).toBe(0);
    window.history.replaceState(null, '', '/');
  });

  it.each(['second-factor', 'click'] as const)('asks for one second factor for the shown selection (level %s)', async level => {
    const batch: OperatorBatch = { id: 'opb_two', actor: 'operator-agent:ops/session:s1', principalName: 'ops console',
      class: 'cards.accept-override', instructionSource: 'owner-chat', expiresAt: '2026-11-28T12:00:00Z', state: 'pending', level,
      items: [0, 1].map(index => ({ index, title: `Card ${index}`, request: { card: `TEST-${index}`, project: 'demo',
        targetLane: '6-completed', reason: 'Owner asked' }, reservation: null, refusal: null, state: 'pending', resultReason: null })) };
    TestBed.configureTestingModule({ imports: [OperatorBatchSheetComponent], providers: [
      provideHttpClient(withInterceptors([sessionSecurityInterceptor])), provideHttpClientTesting(), provideRouter([])] });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(OperatorBatchSheetComponent);
    TestBed.inject(OperatorBatchesService).batches.set([batch]);
    fixture.componentInstance.open(batch);
    fixture.detectChanges();
    const sheet = document.querySelector('[data-testid=operator-batch-sheet]')!;
    expect(sheet.querySelector('app-owner-step-up')).toBeNull();

    const decided = fixture.componentInstance.decide(true);
    const url = '/api/auth/iam/operator-batches/opb_two/decide';
    const list = (request: { method: string; url: string }) => request.method === 'GET' && request.url === '/api/auth/iam/operator-batches';
    http.match(list).forEach(request => request.flush([batch]));
    if (level === 'click') {
      // The level was raised after the batch was submitted, so the server refuses the click.
      http.expectOne(url).flush({ error: 'step-up-required' }, { status: 403, statusText: 'Forbidden' });
      (await vi.waitFor(() => http.expectOne(list))).flush([batch]);
    } else http.expectNone(url);
    await decided;
    fixture.detectChanges();
    expect(sheet.querySelector('[data-testid="step-up-action"]')?.textContent).toContain('You confirm: run 2 items of this batch by ops console.');
    expect([...sheet.querySelectorAll('.batch-sheet__footer .btn--primary')].map(button => button.textContent?.trim())).toEqual(['Verify and send']);

    const code = sheet.querySelector<HTMLInputElement>('[data-testid="operator-batch-code"]')!;
    code.value = '123456';
    code.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    sheet.querySelector<HTMLButtonElement>('app-owner-step-up button')!.click();
    const verify = http.expectOne(request => request.url.endsWith('/auth/step-up'));
    expect(verify.request.body.purpose).toEqual({
      action: 'operator-batch.decide', method: 'POST', path: url, query: '', body: '{"selected":[0,1],"approve":true}',
    });
    verify.flush({});
    const sent = await vi.waitFor(() => http.expectOne(url));
    expect(sent.request.serializeBody()).toBe(verify.request.body.purpose.body);
    fixture.componentInstance.close();
    window.history.replaceState(null, '', '/');
  });

  it('selects all selectable items, names why an item cannot be selected, and shows the agent source text (AGT-4743)', () => {
    const refusal = 'The operator agent ops console has no role binding for project Agent Studio. Add one in Settings > Access > Role bindings.';
    const batch: OperatorBatch = { id: 'opb_dialog', actor: 'operator-agent:ops/session:s1', principalName: 'ops console',
      class: 'cards.archive-override', instructionSource: 'unstated', instructionSourceText: 'Owner chat 06.12.2026: archive the stale cards',
      expiresAt: '2026-12-06T22:00:00Z', state: 'pending',
      items: [0, 1, 2].map(index => ({ index, title: `Card ${index}`, request: { card: `AGT-${index}`, project: 'Agent Studio',
        targetLane: '7-archive', reason: 'Unintegrated delivery the Owner asked to drop' }, reservation: null,
        refusal: index === 1 ? refusal : null, state: 'pending', resultReason: null })) };
    const service = { batches: signal([batch]), busy: signal(false), error: signal(null), stepUp: signal(null),
      load: vi.fn(() => Promise.resolve()), target: OperatorBatchesService.prototype.target, decide: vi.fn(async () => true) };
    TestBed.configureTestingModule({ imports: [OperatorBatchSheetComponent], providers: [provideHttpClient(),
      provideHttpClientTesting(), provideRouter([]), { provide: OperatorBatchesService, useValue: service }] });
    const fixture = TestBed.createComponent(OperatorBatchSheetComponent);
    fixture.componentInstance.open(batch);
    fixture.componentInstance.toggle(0, false);
    fixture.detectChanges();
    const root = document.querySelector('[data-testid=operator-batch-sheet]')!;
    expect(root.querySelector('[data-testid=operator-batch-source-text]')?.textContent).toContain('Owner chat 06.12.2026: archive the stale cards');
    expect(root.querySelector('[data-testid=operator-batch-refusal]')?.textContent).toContain(refusal);
    const all = root.querySelector('[data-testid=operator-batch-select-all]') as HTMLInputElement;
    expect(all.checked).toBe(false);
    all.click();
    fixture.detectChanges();
    expect([...fixture.componentInstance.selected()].sort()).toEqual([0, 2]);
    expect(all.checked).toBe(true);
    all.click();
    expect(fixture.componentInstance.selected().size).toBe(0);
    fixture.componentInstance.close();
    window.history.replaceState(null, '', '/');
  });
});
