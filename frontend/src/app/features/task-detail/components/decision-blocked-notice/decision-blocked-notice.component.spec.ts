import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it, vi } from 'vitest';
import { DecisionBlockedNoticeComponent } from './decision-blocked-notice.component';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import type { TaskInfo } from '../../../../models/task.model';

async function mount(info: Partial<TaskInfo>) {
  const navigation = { openReferenceOrNotify: vi.fn(() => true) };
  await TestBed.configureTestingModule({
    imports: [DecisionBlockedNoticeComponent],
    providers: [
      provideZonelessChangeDetection(),
      { provide: TaskReferenceNavigationService, useValue: navigation },
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(DecisionBlockedNoticeComponent);
  fixture.componentRef.setInput('job', { id: 'dep', kind: 'task', ...info } as TaskInfo);
  fixture.detectChanges();
  return { fixture, host: fixture.nativeElement as HTMLElement, navigation };
}

describe('DecisionBlockedNoticeComponent (AGT-2795)', () => {
  it('shows both design questions for the delivery and clears only the answered hold', async () => {
    const rule = { id: 'DEC-AGT-5074', kind: 'design.rule.change', question: 'Accept the rule?',
      choice: null, blocksAcceptance: true, message: 'A rule decision is required.' };
    const ui = { ...rule, id: 'DEC-AGT-5075', kind: 'design.review.ui', question: 'Waive the cited rule?' };
    const { fixture, host } = await mount({ designDecisions: [rule, ui] });
    expect(host.querySelectorAll('a')).toHaveLength(2);
    expect(host.querySelector('a')?.getAttribute('href')).toBe('#/decisions/DEC-AGT-5074');
    expect(host.textContent).toContain(ui.question);
    fixture.componentRef.setInput('job', { id: 'dep', designDecisions: [
      { ...rule, blocksAcceptance: false, choice: 'accept' }, ui,
    ] });
    fixture.detectChanges();
    const notices = host.querySelectorAll('[data-testid="design-decision"]');
    expect(notices[0].textContent).toContain('Design decision recorded');
    expect(notices[1].textContent).toContain('Acceptance blocked');
    expect(host.textContent).not.toContain('cannot be claimed');
  });

  it('stays empty when nothing blocks the card', async () => {
    const { host } = await mount({ blockedBy: [] });
    expect(host.querySelector('[data-testid="decision-blocked-notice"]')).toBeNull();
  });

  it('names the pending decision, links it, and explains the claim guard', async () => {
    const { fixture, host, navigation } = await mount({
      blockedBy: ['AGT-2792'],
      waitsOn: {
        blocked: true, cycleDetected: false,
        items: [{ key: 'AGT-2792', resolved: true, fulfilled: false, pendingDecision: true, targetTitle: 'Stable release contract' }],
      },
    });
    const notice = host.querySelector('[data-testid="decision-blocked-notice"]');
    expect(notice?.textContent).toContain('Blocked by');
    expect(notice?.querySelector('[data-testid="decision-blocked-state"]')?.getAttribute('data-tone')).toBe('warning');
    expect(notice?.textContent).toContain('Stable release contract');
    expect(notice?.textContent).toContain('cannot be claimed or moved to Ready or In Progress');
    const link = host.querySelector('[data-testid="decision-blocked-link"]') as HTMLButtonElement;
    expect(link.textContent?.trim()).toBe('AGT-2792');
    link.click();
    fixture.detectChanges();
    // The shared open path also explains a card that is not loaded.
    expect(navigation.openReferenceOrNotify).toHaveBeenCalledWith('AGT-2792');
  });
});
