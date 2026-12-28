import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { MemberPresentationApprovalComponent } from './member-presentation-approval.component';

const proposal = {
  id: 'reply-1', contextKey: 'project:demo', status: 'proposed', rationale: 'You asked for details three times.',
  args: { member: 'prs_quinn', changes: [{ field: 'answerLength.chat', label: 'Answers in the chat', before: null, after: 'Full' }] },
  impactPreview: { kind: 'team', id: 'ws:demo', chatProposalId: 'reply-1' },
};
const record = '/api/decision-records/DEC-1';
const route = '/api/runner/project:demo/orchestrator-chat/proposals/reply-1/';

describe('MemberPresentationApprovalComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  function mount() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(MemberPresentationApprovalComponent);
    fixture.componentRef.setInput('recordId', 'DEC-1');
    let decided = 0;
    fixture.componentInstance.decided.subscribe(() => decided++);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const click = (label: string) => [...root.querySelectorAll('button')].find(button => button.textContent?.trim() === label)!.click();
    return { fixture, root, click, http: TestBed.inject(HttpTestingController), decided: () => decided };
  }

  it('shows old value, new value and reason, and approves with the preview it showed', async () => {
    const { fixture, root, click, http, decided } = mount();
    http.expectOne(record + '/chat-proposal').flush(proposal);
    await fixture.whenStable();
    expect(root.querySelector('[data-field="answerLength.chat"]')?.textContent).toContain('Not set');
    expect(root.querySelector('[data-field="answerLength.chat"]')?.textContent).toContain('Full');
    expect(root.textContent).toContain('You asked for details three times.');
    http.expectOne('/api/changes/preview').flush({ id: 'preview-1', blocked: false });
    await fixture.whenStable();
    click('Approve');
    const approve = http.expectOne(route + 'approve');
    expect(approve.request.headers.get('X-Change-Preview')).toBe('preview-1');
    approve.flush({ proposal: { ...proposal, status: 'executed' } });
    expect(decided()).toBe(1);
    http.verify();
  });

  it('keeps the message and takes the buttons away when the team changed in the meantime', async () => {
    const { fixture, root, click, http, decided } = mount();
    http.expectOne(record + '/chat-proposal').flush(proposal);
    await fixture.whenStable();
    http.expectOne('/api/changes/preview').flush({ id: 'preview-1', blocked: false });
    await fixture.whenStable();
    click('Approve');
    http.expectOne(route + 'approve').flush(
      { code: 'team-version-changed', error: 'Nothing was applied.', proposal: { ...proposal, status: 'failed' } },
      { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Nothing was applied.');
    expect(root.querySelectorAll('button')).toHaveLength(0);
    expect(decided()).toBe(0);
    http.verify();
  });

  it('can reject a decision whose chat has no proposal any more', async () => {
    const { fixture, click, http, decided } = mount();
    http.expectOne(record + '/chat-proposal').flush(null, { status: 404, statusText: 'Not found' });
    await fixture.whenStable();
    click('Reject');
    const reject = http.expectOne(record + '/resolve-chat-proposal');
    expect(reject.request.body).toEqual({ choice: 'reject' });
    reject.flush({});
    expect(decided()).toBe(1);
    http.verify();
  });
});
