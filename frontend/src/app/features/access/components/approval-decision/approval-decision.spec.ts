import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import type { OperatorApproval } from '../../models/operator-approval.model';
import { OperatorApprovalsService } from '../../services/operator-approvals.service';
import { fakeOperatorApprovalsService, operatorApproval } from '../../testing/approval-fixtures';
import { ApprovalDecisionComponent } from './approval-decision';

describe('ApprovalDecisionComponent', () => {
  function render(overrides: Partial<OperatorApproval> = {}) {
    const service = fakeOperatorApprovalsService([operatorApproval(overrides)]);
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), { provide: OperatorApprovalsService, useValue: service }],
    });
    const fixture = TestBed.createComponent(ApprovalDecisionComponent);
    fixture.componentRef.setInput('approvalId', 'apr_wait');
    const decided = vi.fn();
    fixture.componentInstance.decided.subscribe(decided);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const find = <T extends HTMLElement = HTMLElement>(id: string) => host.querySelector<T>(`[data-testid="${id}"]`);
    const click = async (id: string) => {
      find(id)!.click();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    return { fixture, service, decided, host, find, click };
  }

  it('starts with the sentence and approves a click request in place', async () => {
    const { service, decided, find, click } = render({ level: 'click' });
    expect(service.load).toHaveBeenCalledTimes(1);
    expect(find('approval-sentence')?.textContent).toBe('Delete card AGT-12');
    expect(find('approval-notice')).toBeNull();
    await click('approval-approve');
    expect(service.decide).toHaveBeenCalledExactlyOnceWith('apr_wait', 'approve', '');
    expect(decided).toHaveBeenCalledTimes(1);
  });

  it('asks for the second factor first and then runs the chosen decision', async () => {
    const { fixture, service, host, find, click } = render();
    await click('approval-reject');
    expect(service.decide).not.toHaveBeenCalled();
    expect(find('approval-approve')).toBeNull();
    expect(host.querySelector('app-owner-step-up')?.textContent).toContain('Verify and reject');
    expect(find('step-up-action')?.textContent).toBe('You confirm: deny Delete data for studio-operator: Delete card AGT-12.');
    expect(fixture.componentInstance.purpose()).toMatchObject({
      action: 'operator-approval.decide', method: 'POST', url: '/api/auth/iam/operator-approvals/apr_wait/reject', body: {},
    });
    await fixture.componentInstance.verified();
    expect(service.decide).toHaveBeenCalledExactlyOnceWith('apr_wait', 'reject', '');
  });

  it('shows the notice directly before the approve button and stays open after a refusal', async () => {
    const contentNotice = 'This request is cut because it is too long to show.';
    const { service, decided, find, click, fixture } = render({ level: 'click', explanation: { ...operatorApproval().explanation, contentNotice } });
    expect(find('approval-notice')?.textContent).toBe(contentNotice);
    expect(find('approval-notice')?.nextElementSibling?.contains(find('approval-approve'))).toBe(true);
    service.decide.mockResolvedValueOnce(null as never);
    service.decisionErrors.set({ apr_wait: 'The confirmation attempt failed.' });
    await click('approval-approve');
    fixture.detectChanges();
    expect(decided).not.toHaveBeenCalled();
    expect(find('approval-decision')?.textContent).toContain('The confirmation attempt failed.');
    expect(find('approval-approve')).not.toBeNull();
  });

  it('shows what became of a decided request and tells other people who decides', () => {
    const { fixture, service, find, host } = render({ state: 'expired' });
    expect(find('approval-outcome')?.textContent).toContain('Not decided within 15 minutes');
    expect(find('approval-approve')).toBeNull();
    service.approvals.set([]);
    service.state.set('denied');
    fixture.detectChanges();
    expect(host.textContent).toContain('Only an Owner can read and decide this approval.');
  });
});
