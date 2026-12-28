import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { TaskCardLaneFactsComponent } from './task-card-lane-facts';

const STORED = 'The remote agent reported a blocker: h11-codex-delivery-proof';
const PLAIN = 'The agent could not continue: the proof of a delivery with Codex is missing.';

function render(job: Partial<TaskInfo>): HTMLElement {
  TestBed.configureTestingModule({
    imports: [TaskCardLaneFactsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(TaskCardLaneFactsComponent);
  fixture.componentRef.setInput('job', { state: '5e-escalated', parkedBlocker: { blockerType: 'agent-blocked', reason: STORED }, ...job } as TaskInfo);
  fixture.componentRef.setInput('part', 'reason');
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('TaskCardLaneFactsComponent (AGT-5405)', () => {
  it('shows the plain reason and offers the stored text', () => {
    const root = render({ plainReason: PLAIN });
    const line = root.querySelector('[data-testid="task-card-escalation-reason"]');
    expect(line?.textContent).toContain(PLAIN);
    expect(line?.textContent).not.toContain('h11-codex');
    expect(root.querySelector('button')?.textContent).toContain('Technical details');
  });

  it('shows the stored reason of an older server without a second copy', () => {
    const root = render({});
    expect(root.textContent).toContain(STORED);
    expect(root.querySelector('button')).toBeNull();
  });

  it('shows no reason outside Escalated', () => {
    expect(render({ state: '5-human-review', plainReason: PLAIN }).textContent?.trim()).toBe('');
  });
});
