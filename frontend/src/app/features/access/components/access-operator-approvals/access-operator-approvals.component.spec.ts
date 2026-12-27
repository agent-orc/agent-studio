import { provideHttpClient } from '@angular/common/http';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { AccessService } from '../../services/access.service';
import { OperatorApprovalsService } from '../../services/operator-approvals.service';
import { fakeAccessService } from '../../testing/access-fixtures';
import { approvalIdFromHash } from '../../models/operator-approval.model';
import { fakeOperatorApprovalsService, operatorApproval } from '../../testing/approval-fixtures';
import { AccessOperatorApprovalsComponent } from './access-operator-approvals.component';

describe('AccessOperatorApprovalsComponent', () => {
  let approvals: ReturnType<typeof fakeOperatorApprovalsService>;
  let fixture: ComponentFixture<AccessOperatorApprovalsComponent>;
  let element: HTMLElement;

  beforeEach(async () => {
    approvals = fakeOperatorApprovalsService([
      operatorApproval(),
      operatorApproval({
        id: 'apr_web', operation: 'secrets.change', operationTitle: 'Change secrets', method: 'POST',
        path: '/api/projects/PROJ-001/secrets', query: '', parameters: '{\n  "name": "DEPLOY_VALUE",\n  "value": "[masked]"\n}',
        instructionSource: 'web-page', reason: null, requestedAt: '2026-11-04T09:05:00Z', expiresAt: '2026-11-04T09:20:00Z',
        explanation: { sentence: 'Save secret DEPLOY_VALUE for project PROJ-001', effect: 'Programs that use this name get the new value.',
          undo: 'Can be undone: no, the earlier value must be entered again.', contentNotice: 'Values that look like secrets are hidden.' },
      }),
      operatorApproval({
        id: 'apr_done', state: 'used', decidedBy: 'usr_owner', decidedAt: '2026-11-04T08:40:00Z', usedAt: '2026-11-04T08:41:00Z',
        resultStatus: 200, requestedAt: '2026-11-04T08:30:00Z',
      }),
    ]);
    window.location.hash = '#/workspace/settings/access?approval=apr_web';
    await TestBed.configureTestingModule({
      imports: [AccessOperatorApprovalsComponent],
      providers: [
        provideZonelessChangeDetection(), provideHttpClient(),
        { provide: OperatorApprovalsService, useValue: approvals },
        { provide: AccessService, useValue: fakeAccessService() },
      ],
    }).compileComponents();
    fixture = TestBed.createComponent(AccessOperatorApprovalsComponent);
    fixture.detectChanges();
    element = fixture.nativeElement as HTMLElement;
  });

  afterEach(() => { window.location.hash = ''; });

  const byTestId = <T extends HTMLElement = HTMLElement>(id: string) => element.querySelector(`[data-testid="${id}"]`) as T | null;

  it('starts each waiting request with its sentence and keeps the request below "Show the request"', () => {
    const waiting = byTestId('access-approval-apr_wait')!;
    expect(byTestId('access-approval-sentence-apr_wait')?.textContent).toBe('Delete card AGT-12');
    expect(byTestId('approval-undo-apr_wait')?.textContent).toBe('Can be undone: no.');
    const request = waiting.querySelector<HTMLElement>('#approval-request-apr_wait')!;
    expect(request.hidden).toBe(true);
    byTestId<HTMLButtonElement>('approval-show-request-apr_wait')!.click();
    fixture.detectChanges();
    expect(request.hidden).toBe(false);
  });

  it('says next to Confirm and in the selection bar when content is cut or hidden', () => {
    expect(byTestId('access-approval-notice-apr_wait')).toBeNull();
    const notice = 'Values that look like secrets are hidden.';
    expect(byTestId('access-approval-notice-apr_web')?.textContent).toBe(notice);
    byTestId<HTMLInputElement>('access-approvals-select-all')!.click();
    fixture.detectChanges();
    expect(byTestId('access-approvals-bar-hint')?.textContent).toContain('1 of them does not show all content.');
  });

  it('shows each waiting request with request line, parameters, digest, target, session, source and reason', () => {
    const waiting = byTestId('access-approval-apr_wait')!.textContent ?? '';
    expect(waiting).toContain('T2 high risk');
    expect(waiting).toContain('Delete data');
    expect(byTestId('access-approval-request-apr_wait')?.textContent).toBe('DELETE /api/tasks/AGT-12?project=PROJ-001');
    expect(byTestId('access-approval-digest-apr_wait')?.textContent).toBe(`sha256:${'4c1d'.repeat(16)}`);
    expect(waiting).toContain('project:PROJ-001/task:AGT-12');
    expect(waiting).toContain('operator-agent:opa_ops/session:ses_morning');
    expect(byTestId('access-approval-source-apr_wait')?.textContent).toBe('Owner chat');
    expect(byTestId('access-approval-reason-apr_wait')?.textContent).toBe('Remove the duplicate card');
    expect(byTestId('access-approval-parameters-apr_web')?.textContent).toContain('"value": "[masked]"');
    expect(byTestId('access-approval-reason-apr_web')?.textContent).toBe('Not stated');
  });

  it('names the confirmation level of each waiting request; a request without one reads as second factor', () => {
    approvals.approvals.update(list => list.map(item => item.id === 'apr_wait' ? { ...item, level: 'click' as const } : item));
    fixture.detectChanges();
    expect(byTestId('access-approval-level-apr_wait')?.textContent).toBe('Click');
    expect(byTestId('access-approval-level-apr_wait')?.getAttribute('data-level')).toBe('click');
    expect(byTestId('access-approval-level-apr_web')?.textContent).toBe('Second factor');
  });

  it('marks content sources as untrusted and the owner chat as trusted', () => {
    expect(byTestId('access-approval-source-apr_web')?.getAttribute('data-tone')).toBe('untrusted');
    expect(byTestId('access-approval-source-apr_web')?.textContent).toBe('Web page');
    expect(byTestId('access-approval-source-apr_wait')?.getAttribute('data-tone')).toBeNull();
  });

  it('lists waiting requests oldest first and focuses the linked one', () => {
    const order = Array.from(element.querySelectorAll('.approvals__pending > li')).map(item => item.getAttribute('data-approval-id'));
    expect(order).toEqual(['apr_wait', 'apr_web']);
    expect(byTestId('access-approval-apr_web')?.getAttribute('data-focused')).toBe('true');
    expect(byTestId('access-approval-apr_wait')?.getAttribute('data-focused')).toBeNull();
  });

  it('confirms a click request with the entered note and no second factor', async () => {
    approvals.approvals.update(list => list.map(item => item.id === 'apr_wait' ? { ...item, level: 'click' as const } : item));
    fixture.detectChanges();
    const note = byTestId<HTMLInputElement>('access-approval-note-apr_wait')!;
    note.value = 'Duplicate confirmed';
    note.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    const confirm = byTestId<HTMLButtonElement>('access-approval-approve-apr_wait')!;
    expect(confirm.textContent!.trim()).toBe('Confirm');
    confirm.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(approvals.decide).toHaveBeenCalledWith('apr_wait', 'approve', 'Duplicate confirmed');
    expect(byTestId('access-approvals-awaiting')).toBeNull();
  });

  it('asks for the second factor when a second-factor request is denied, and denies it once verified', async () => {
    const deny = byTestId<HTMLButtonElement>('access-approval-reject-apr_web')!;
    expect(deny.textContent!.trim()).toBe('Deny');
    deny.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(approvals.decide).not.toHaveBeenCalled();
    expect(byTestId('access-approvals-awaiting')?.textContent).toContain('Enter your second factor below to deny this request: Save secret DEPLOY_VALUE for project PROJ-001.');

    fixture.componentInstance.onVerified();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(approvals.decide).toHaveBeenCalledExactlyOnceWith('apr_web', 'reject', '');
    expect(byTestId('access-approvals-awaiting')).toBeNull();
  });

  it('confirms several selected requests with one second factor and one decision', async () => {
    const confirmSelected = byTestId<HTMLButtonElement>('access-approvals-confirm-selected')!;
    expect(confirmSelected.disabled).toBe(true);
    expect(byTestId('access-approvals-bar-hint')?.textContent).toBe('Select requests to confirm or deny several at once.');

    byTestId<HTMLInputElement>('access-approvals-select-all')!.click();
    fixture.detectChanges();
    expect(byTestId<HTMLInputElement>('access-approval-select-apr_wait')!.checked).toBe(true);
    expect(byTestId<HTMLInputElement>('access-approval-select-apr_web')!.checked).toBe(true);
    expect(confirmSelected.disabled).toBe(false);
    expect(confirmSelected.textContent!.trim()).toBe('Confirm 2 selected');
    expect(byTestId('access-approvals-bar-hint')?.textContent).toContain('2 selected. One second factor confirms or denies all of them.');
    const note = byTestId<HTMLInputElement>('access-approval-note-apr_web')!;
    note.value = 'Rotation agreed';
    note.dispatchEvent(new Event('input'));

    confirmSelected.click();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(approvals.decideMany).not.toHaveBeenCalled();
    expect(byTestId('access-approvals-awaiting')?.textContent).toContain('to confirm 2 requests');

    fixture.componentInstance.onVerified();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(approvals.decideMany).toHaveBeenCalledExactlyOnceWith(
      [{ id: 'apr_wait', note: '' }, { id: 'apr_web', note: 'Rotation agreed' }], 'approve');
    expect(approvals.decide).not.toHaveBeenCalled();
    // The step-up was spent: the next second-factor decision asks again.
    expect(fixture.componentInstance.factorFresh()).toBe(false);
    expect(fixture.componentInstance.selected().size).toBe(0);
  });

  it('confirms selected click requests at once and names why the buttons wait', async () => {
    approvals.approvals.update(list => list.map(item => item.state === 'pending' ? { ...item, level: 'click' as const } : item));
    fixture.detectChanges();
    byTestId<HTMLInputElement>('access-approval-select-apr_wait')!.click();
    byTestId<HTMLInputElement>('access-approval-select-apr_web')!.click();
    fixture.detectChanges();
    expect(byTestId('access-approvals-bar-hint')?.textContent).toContain('2 selected, all at level Click: no second factor is needed.');
    byTestId<HTMLButtonElement>('access-approvals-deny-selected')!.click();
    await fixture.whenStable();
    expect(approvals.decideMany).toHaveBeenCalledExactlyOnceWith([{ id: 'apr_wait', note: '' }, { id: 'apr_web', note: '' }], 'reject');

    approvals.state.set('loading');
    approvals.canDecide.set(false);
    fixture.detectChanges();
    expect(byTestId<HTMLButtonElement>('access-approval-approve-apr_wait')!.disabled).toBe(true);
    expect(byTestId('access-approval-apr_wait')!.textContent).toContain('Checking the current request state…');
    expect(byTestId('access-approvals-bar-hint')?.textContent).toBe('Checking the current request state…');
  });

  it('keeps decided requests in a quiet history with their result', () => {
    const row = byTestId('access-approval-apr_done')!;
    expect(row.getAttribute('data-state')).toBe('used');
    expect(row.textContent).toContain('Executed');
    expect(row.textContent).toContain('Ran, answered 200');
    expect(row.textContent).toContain('Owner');
    expect(byTestId('access-approval-approve-apr_done')).toBeNull();
  });

  it('says so when nothing is waiting, and what became of a linked request', () => {
    approvals.approvals.set([operatorApproval({ id: 'apr_done', state: 'rejected', decidedAt: '2026-11-04T08:40:00Z', decisionNote: 'Not needed' })]);
    window.location.hash = '#/workspace/settings/access?approval=apr_done';
    window.dispatchEvent(new HashChangeEvent('hashchange'));
    fixture.detectChanges();
    expect(byTestId('access-approvals-empty')?.textContent).toContain('raise its level under Confirmation levels');
    expect(byTestId('access-approval-code')).toBeNull();
    expect(byTestId('access-approval-linked')?.textContent).toContain('rejected: Delete data, Not needed');
  });

  it('reads the linked approval from the hash route and ignores other segments', () => {
    expect(approvalIdFromHash('#/workspace/settings/access?approval=apr_x')).toBe('apr_x');
    expect(approvalIdFromHash('#/workspace/settings/access?approval=apr_x&filters=lane%3Dready')).toBe('apr_x');
    expect(approvalIdFromHash('#/workspace/settings/access')).toBeNull();
    expect(approvalIdFromHash('#filters=approval%3Dapr_x')).toBeNull();
  });
});
