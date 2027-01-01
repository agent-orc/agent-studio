import { studioHint } from '../../../testing/studio-hint';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { NowTickService } from '../../services/now-tick.service';
import { CardWaitingLineComponent } from './card-waiting-line';
import { TaskReferenceNavigationService } from '../../services/task-reference-navigation.service';
import type { TaskInfo } from '../../models/task.model';

describe('CardWaitingLineComponent', () => {
  const openReferenceOrNotify = vi.fn();
  const now = signal(Date.parse('2026-11-27T10:00:00Z'));
  beforeEach(() => {
    openReferenceOrNotify.mockReset();
    now.set(Date.parse('2026-11-27T10:00:00Z'));
    TestBed.configureTestingModule({
      imports: [CardWaitingLineComponent],
      providers: [provideZonelessChangeDetection(),
        { provide: TaskReferenceNavigationService, useValue: { openReferenceOrNotify } },
        { provide: NowTickService, useValue: { now } }],
    });
  });

  it('renders the server reason and leaves a claimable card empty', () => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    fixture.componentRef.setInput('task', { waitingReason: 'waits for a free slot' } as TaskInfo);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('waits for a free slot');
    fixture.componentRef.setInput('task', {} as TaskInfo);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent.trim()).toBe('');
  });

  it('shows a runner access reason in full, because its end names who can change it', () => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    const line = () => fixture.nativeElement.querySelector('[data-testid="card-waiting-reason"]') as HTMLElement;
    fixture.componentRef.setInput('task', { state: '2-ready', waitingReason: 'a is not allowed to work in b.',
      pickupHold: { mechanism: 'runner-project-binding' } } as TaskInfo);
    fixture.detectChanges();
    expect(line().classList).toContain('waiting-line--full');
    fixture.componentRef.setInput('task', { state: '2-ready', waitingReason: 'waits for a free slot' } as TaskInfo);
    fixture.detectChanges();
    expect(line().classList).not.toContain('waiting-line--full');
  });

  it.each([false, true])('shows the conflict hold from live status (detail=%s)', detail => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    const reason = 'held by the conflict recovery of AGT-4099 for one.cs since 2026-11-27 08:00:00 UTC. '
      + 'Released when AGT-4099 lands or leaves Ready, Progress and Auto Review.';
    const task = {
      state: '4-auto-review',
      liveStatus: { attempt: 1, nextSteps: [], queue: {
        kind: 'review', state: 'integration', reasonCode: 'integration-conflict-hold', reason,
      } },
    } satisfies Partial<TaskInfo>;
    fixture.componentRef.setInput('detail', detail);
    fixture.componentRef.setInput('task', task);
    fixture.detectChanges();
    const line = () => fixture.nativeElement.querySelector('[data-testid="card-waiting-reason"]');
    expect(line()?.textContent.trim()).toBe(reason);
    expect(studioHint(line())).toBe(reason);

    fixture.componentRef.setInput('task', { ...task, liveStatus: { ...task.liveStatus, queue: {
      kind: 'review', state: 'integration', reason: 'integration queue position 1 of 1; nothing in front',
    } } });
    fixture.detectChanges();
    expect(line()).toBeNull();
  });

  it('shows the same reason and navigable dependencies and transitive holders in detail', () => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    fixture.componentRef.setInput('detail', true);
    fixture.componentRef.setInput('task', {
      waitingReason: 'waits for AGT-1 (escalated)',
      waitsOn: { items: [{ key: 'AGT-1', fulfilled: false }] },
      transitiveWaiters: { count: 2, keys: ['AGT-2', 'AGT-3'] },
    } as TaskInfo);
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('holds 2 cards:');
    const links = [...fixture.nativeElement.querySelectorAll('a')] as HTMLAnchorElement[];
    expect(links.map(link => link.textContent?.trim())).toEqual(['AGT-2', 'AGT-3', 'AGT-1']);
    links[0].click();
    expect(openReferenceOrNotify).toHaveBeenCalledWith('AGT-2');
  });

  const dispatchTask = {
    state: '2-ready',
    waitingReason: 'dispatch rule: plan slot: waits for AGT-9 until 2026-11-27 10:05:00Z.',
    dispatchPlanPosition: 3,
    pickupHold: { mechanism: 'dispatch-plan', reason: 'plan slot', sinceUtc: '2026-11-27T09:00:00Z',
      expiresAtUtc: '2026-11-27T10:05:00Z', unsatisfiable: false, resolutions: [] },
  } as unknown as TaskInfo;

  it('AGT-4223: keeps the dispatch position on one line and stops presenting an expired plan without a new payload', () => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    fixture.componentRef.setInput('task', dispatchTask);
    fixture.detectChanges();
    const lines = () => fixture.nativeElement.querySelectorAll('[data-testid="card-waiting-reason"]');
    expect(lines().length).toBe(1);
    expect(lines()[0].textContent).toContain('Dispatch #3');
    expect(lines()[0].textContent).toContain('dispatch rule: plan slot');

    now.set(Date.parse('2026-11-27T10:05:01Z'));
    fixture.detectChanges();
    expect(lines().length).toBe(1);
    expect(lines()[0].textContent).toContain('dispatch plan expired, awaiting refresh');
    expect(lines()[0].textContent).not.toContain('dispatch rule');
    expect(fixture.nativeElement.querySelector('[data-testid="dispatch-plan-position"]')).toBeNull();
  });

  it('AGT-4223: leaves other server reasons untouched after the clock moves', () => {
    const fixture = TestBed.createComponent(CardWaitingLineComponent);
    fixture.componentRef.setInput('task', { state: '2-ready', waitingReason: 'waits for a free slot', dispatchPlanPosition: 2,
      pickupHold: { mechanism: 'dispatch-rejection', reason: 'x', sinceUtc: '', expiresAtUtc: '2026-11-27T10:05:00Z',
        unsatisfiable: false, resolutions: [] } } as unknown as TaskInfo);
    now.set(Date.parse('2026-11-28T00:00:00Z'));
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent.trim()).toBe('waits for a free slot');
  });
});
