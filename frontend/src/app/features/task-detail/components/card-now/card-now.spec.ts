import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NotificationService } from '@studio/ui/services/notification.service';
import { Subject, of, throwError, type Observable } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { AuthSessionState, type AuthStatus } from '../../../../services/auth.service';
import { NowTickService } from '../../../../services/now-tick.service';
import { TaskService } from '../../../../services/task.service';
import type { StudioTabTriage } from '../../state/task-toolbar.model';
import { CardNowComponent } from './card-now';
import { cardNow } from './card-now.model';
import { cardWay } from './card-way/card-way.model';

const TRIAGE: StudioTabTriage = { hasActions: true, primaryId: 'mark-done', primaryLabel: 'Accept', primaryTooltip: 'Accept',
  awaitingGit: false, blockedByIntegration: false, actingId: null, menuItems: [] };

@Component({
  imports: [CardNowComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  // eslint-disable-next-line @angular-eslint/component-max-inline-declarations -- The host exists only in this spec.
  template: `<app-card-now [info]="info()" [now]="now()" [way]="way()" [triage]="triage()" [runHeld]="runHeld()"
    (accept)="events.push('accept')" (decided)="events.push('decided')" (run)="events.push('run')" (stop)="events.push('stop')" (openBrief)="events.push('brief')">
    <p data-testid="notice">A notice</p></app-card-now>`,
})
class HostComponent {
  readonly info = signal({} as TaskInfo);
  readonly running = signal(false);
  readonly triage = signal<StudioTabTriage | null>(TRIAGE);
  readonly runHeld = signal<string | null>(null);
  readonly events: string[] = [];
  now = () => cardNow({ info: this.info(), running: this.running(), escalated: false, delivery: null });
  way = () => cardWay(this.info(), this.now(), null);
}

interface Options {
  info?: Record<string, unknown>;
  triage?: StudioTabTriage | null;
  role?: 'reviewer' | 'contributor';
  acceptHumanReview?: () => Observable<unknown>;
  sendBackHumanReview?: () => Observable<unknown>;
}

function mount(state: string, options: Options = {}) {
  const calls = {
    acceptHumanReview: vi.fn(options.acceptHumanReview ?? (() => of({}))), sendBackHumanReview: vi.fn(options.sendBackHumanReview ?? (() => of({}))),
    refresh: vi.fn(), success: vi.fn(), error: vi.fn(),
  };
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(),
    { provide: TaskService, useValue: calls }, { provide: NotificationService, useValue: calls },
    { provide: NowTickService, useValue: { now: signal(Date.parse('2026-12-28T12:30:00')) } }] });
  TestBed.inject(AuthSessionState).status.set({ profile: 'networked', bootstrapRequired: false, authenticated: true, user: { id: 'usr', username: 'usr',
    displayName: 'Usr', role: options.role === 'contributor' ? 'contributor' : 'operator', projects: ['shop'], disabled: false, mustChangePassword: false,
    reviewerProjects: options.role === 'reviewer' ? ['Shop'] : undefined } } as AuthStatus);
  const fixture = TestBed.createComponent(HostComponent);
  fixture.componentInstance.info.set({ id: 'SHOP-7', taskKey: '/shop/tasks::SHOP-7', state, projectName: 'shop', watchPath: '/shop/tasks', enteredLaneAt: '2026-12-28T11:58:00', ...options.info } as unknown as TaskInfo);
  if (options.triage !== undefined) fixture.componentInstance.triage.set(options.triage);
  fixture.detectChanges();
  const byId = <T extends HTMLElement>(id: string) => (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="${id}"]`);
  const click = (id: string) => { byId(id)!.click(); fixture.detectChanges(); };
  const write = (text: string) => {
    const field = byId<HTMLTextAreaElement>('human-review-note')!;
    field.value = text;
    field.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  };
  const show = (id: string, changes: Partial<TaskInfo> = {}) => {
    fixture.componentInstance.info.update(info => ({ ...info, id, taskKey: `/shop/tasks::${id}`, ...changes }));
    fixture.detectChanges();
  };
  return { ...calls, fixture, host: fixture.componentInstance, byId, click, write, show };
}

describe('CardNowComponent (AGT-5867)', () => {
  it('shows the decision, since when it waits, what stops the card and the way', () => {
    const { byId } = mount('5-human-review');
    expect(byId('card-now')!.classList).toContain('now--person');
    expect(byId('card-now-headline')!.textContent).toContain('You decide: accept or send back');
    expect(byId('card-now-since')!.textContent).toBe('Since 28 Dec, 11:58, 32m');
    expect(byId('card-now-stops')!.contains(byId('notice'))).toBe(true);
    expect(byId('card-way-accept')!.getAttribute('aria-current')).toBe('step');
  });

  it('accepts with the lane action of the head and its checks', () => {
    const { click, host, acceptHumanReview } = mount('5-human-review');
    click('human-review-accept');
    expect(host.events).toEqual(['accept']);
    expect(acceptHumanReview).not.toHaveBeenCalled();
  });

  it.each([
    ['the merge is missing', { blockedByIntegration: true, primaryTooltip: 'The delivery is not on develop.' }, 'The delivery is not on develop.'],
    ['a decision is open', { blockedByDecision: true, primaryTooltip: 'Choose a draft first.' }, 'Choose a draft first.'],
    ['the gate is red', { refusal: { reason: 'The review returned concerns.', action: 'review-again', actionLabel: 'Review again', source: 'server', replacesAccept: true } }, 'The review returned concerns.'],
  ] as const)('holds Accept and says why when %s', (_name, held, reason) => {
    const { byId, click, host } = mount('5-human-review', { triage: { ...TRIAGE, ...held } as StudioTabTriage });
    expect(byId<HTMLButtonElement>('human-review-accept')!.disabled).toBe(true);
    expect(byId('card-now-held')!.textContent).toBe(reason);
    click('human-review-send-back-open');
    expect(byId('human-review-note')).not.toBeNull();
    expect(host.events).toEqual([]);
  });

  it('sends the card back with the text and refreshes', () => {
    const { byId, click, write, host, sendBackHumanReview, refresh, success } = mount('5-human-review');
    click('human-review-send-back-open');
    expect(byId('human-review-send-back-form')!.textContent).toContain('What should change?');
    write('   ');
    expect(byId<HTMLButtonElement>('human-review-send-back')!.disabled).toBe(true);
    write(' The header is still loud. ');
    click('human-review-send-back');
    expect(sendBackHumanReview).toHaveBeenCalledWith('SHOP-7', 'The header is still loud.', '/shop/tasks');
    expect(success).toHaveBeenCalledWith('Sent back. The card moved to Ready with your note for the next run.');
    expect(refresh).toHaveBeenCalledWith(true);
    expect([host.events, byId('human-review-send-back-form')]).toEqual([['decided'], null]);
  });

  it('keeps the text and shows the reason when the server refuses it', () => {
    const message = 'Only a card in Human Review can be accepted or sent back.';
    const { byId, click, write, host, refresh, error } = mount('5-human-review',
      { sendBackHumanReview: () => throwError(() => ({ status: 409, error: { error: 'not-in-human-review', message } })) });
    click('human-review-send-back-open');
    write('Use the quiet tone.');
    click('human-review-send-back');
    expect(error).toHaveBeenCalledWith(message, 'Send back refused');
    expect(byId('human-review-error')!.textContent).toContain(message);
    expect(byId<HTMLTextAreaElement>('human-review-note')!.value).toBe('Use the quiet tone.');
    expect(refresh).not.toHaveBeenCalled();
    click('human-review-cancel');
    expect([byId('human-review-send-back-form'), byId('human-review-error'), host.events]).toEqual([null, null, []]);
  });

  it('keeps a draft while the same card refreshes and drops it on the next card', () => {
    const { byId, click, write, show, sendBackHumanReview } = mount('5-human-review');
    click('human-review-send-back-open');
    write('Use the quiet tone.');
    show('SHOP-7', { title: 'A new title' });
    expect(byId<HTMLTextAreaElement>('human-review-note')!.value).toBe('Use the quiet tone.');
    show('SHOP-8');
    expect(byId('human-review-send-back-form')).toBeNull();
    click('human-review-send-back-open');
    expect(byId<HTMLTextAreaElement>('human-review-note')!.value).toBe('');
    click('human-review-send-back');
    expect(sendBackHumanReview).not.toHaveBeenCalled();
  });

  it('drops the refusal of a card on the next card', () => {
    const { byId, click, write, show } = mount('5-human-review', { sendBackHumanReview: () => throwError(() => ({ status: 409 })) });
    click('human-review-send-back-open');
    write('Use the quiet tone.');
    click('human-review-send-back');
    expect(byId('human-review-error')).not.toBeNull();
    show('SHOP-8');
    expect(byId('human-review-error')).toBeNull();
  });

  it.each(['accepted by the server', 'refused by the server'])('leaves the next card alone when the earlier decision is %s', outcome => {
    const answer = new Subject<unknown>();
    const { byId, click, write, show, fixture, host, success, error } = mount('5-human-review', { sendBackHumanReview: () => answer });
    click('human-review-send-back-open');
    write('For the first card.');
    click('human-review-send-back');
    expect(byId<HTMLButtonElement>('human-review-send-back')!.disabled).toBe(true);
    show('SHOP-8');
    expect(byId<HTMLButtonElement>('human-review-accept')!.disabled).toBe(false);
    click('human-review-send-back-open');
    write('For the second card.');
    if (outcome.startsWith('accepted')) answer.next({}); else answer.error({ status: 409 });
    fixture.detectChanges();
    expect(byId<HTMLTextAreaElement>('human-review-note')!.value).toBe('For the second card.');
    expect([byId('human-review-error'), host.events]).toEqual([null, []]);
    expect(success.mock.calls.length + error.mock.calls.length).toBe(1);
  });

  it('holds the buttons of a card again when the person returns before the server answers', () => {
    const answer = new Subject<unknown>();
    const { byId, click, write, show, fixture } = mount('5-human-review', { sendBackHumanReview: () => answer });
    click('human-review-send-back-open');
    write('Use the quiet tone.');
    click('human-review-send-back');
    show('SHOP-8');
    show('SHOP-7');
    expect(byId<HTMLButtonElement>('human-review-accept')!.disabled).toBe(true);
    answer.error({ status: 409 });
    fixture.detectChanges();
    expect(byId<HTMLButtonElement>('human-review-accept')!.disabled).toBe(false);
    expect(byId('human-review-error')).not.toBeNull();
  });

  it('only notifies when the page is gone before the server answers', () => {
    const answer = new Subject<unknown>();
    const { click, write, fixture, host, success } = mount('5-human-review', { sendBackHumanReview: () => answer });
    click('human-review-send-back-open');
    write('Use the quiet tone.');
    click('human-review-send-back');
    fixture.destroy();
    answer.next({});
    expect(success).toHaveBeenCalledOnce();
    expect(host.events).toEqual([]);
  });

  it('accepts through the review route for a person who only reviews (AGT-3670)', () => {
    const { click, host, acceptHumanReview, success } = mount('5-human-review', { role: 'reviewer', triage: null });
    click('human-review-accept');
    expect(acceptHumanReview).toHaveBeenCalledWith('SHOP-7', '/shop/tasks');
    expect(success).toHaveBeenCalledWith('Accepted. The card moved to Accepted.');
    expect(host.events).toEqual(['decided']);
  });

  it('offers a Product session the one decision the server allows', () => {
    const { byId } = mount('5-human-review', { role: 'contributor' });
    expect([byId('human-review-accept') !== null, byId('human-review-send-back-open')]).toEqual([true, null]);
  });

  it('starts, stops and opens the brief', () => {
    const ready = mount('2-ready');
    expect(ready.byId('card-now')!.classList).not.toContain('now--person');
    ready.click('card-now-run');
    expect(ready.host.events).toEqual(['run']);
    ready.host.runHeld.set('Another task runs.');
    ready.fixture.detectChanges();
    expect(ready.byId<HTMLButtonElement>('card-now-run')!.disabled).toBe(true);
    expect(ready.byId('card-now-held')!.textContent).toBe('Another task runs.');

    const progress = mount('3-progress');
    progress.host.running.set(true);
    progress.fixture.detectChanges();
    progress.click('card-now-stop');
    const gaps = mount('2-ready', { info: { briefCheck: { status: 'findings', findings: [{}] } } });
    gaps.click('card-now-brief');
    expect([progress.host.events, gaps.host.events]).toEqual([['stop'], ['brief']]);
  });

  it('offers nothing while the review runs and after the acceptance', () => {
    for (const state of ['4-auto-review', '6-completed'])
      expect(mount(state).byId('card-now')!.querySelector('button')).toBeNull();
  });
});
