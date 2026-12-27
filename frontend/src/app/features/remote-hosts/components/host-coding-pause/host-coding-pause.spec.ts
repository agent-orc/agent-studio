import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { HostCodingPause } from '../../../../models/task.model';
import { HostCodingPauseComponent } from './host-coding-pause';

const PAUSE: HostCodingPause = {
  host: 'host-a', state: 'paused', reason: '3 different cards failed on host-a.', startedAt: '2026-12-27T11:20:00Z',
  endsAt: '2026-12-27T11:30:00Z', durationMinutes: 10, testCard: null,
  cards: [{ taskKey: 'AGT-1', failedAt: '2026-12-27T11:10:00Z', reason: 'disk full' },
    { taskKey: 'AGT-2', failedAt: '2026-12-27T11:15:00Z', reason: 'disk full' }],
};

function mount(pause: HostCodingPause, now: string) {
  TestBed.configureTestingModule({ imports: [HostCodingPauseComponent], providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(HostCodingPauseComponent);
  fixture.componentRef.setInput('pause', pause);
  fixture.componentRef.setInput('now', Date.parse(now));
  fixture.detectChanges();
  const element = fixture.nativeElement as HTMLElement;
  return { fixture, element, button: element.querySelector<HTMLButtonElement>('[data-testid="remote-host-action-resume"]')! };
}

describe('HostCodingPauseComponent', () => {
  it('moves from the running pause to its end with the page clock, without a new read', () => {
    const { fixture, element } = mount(PAUSE, '2026-12-27T11:21:00Z');
    expect(element.textContent).toContain('Paused for new coding work for 9 min');
    expect(element.textContent).toContain('Ends');
    fixture.componentRef.setInput('now', Date.parse('2026-12-27T11:31:00Z'));
    fixture.detectChanges();
    expect(element.textContent).toContain('Paused: gets one card next');
    expect(element.textContent).toContain('Ended');
  });

  it('names the card that tests the host', () => {
    expect(mount({ ...PAUSE, state: 'tests-card', testCard: 'AGT-4' }, '2026-12-27T11:31:00Z').element.textContent)
      .toContain('Testing one card: AGT-4');
  });

  it('keeps the row of a card when a later read adds another one', () => {
    const { fixture, element } = mount(PAUSE, '2026-12-27T11:21:00Z');
    const second = element.querySelectorAll('li')[1];
    fixture.componentRef.setInput('pause', { ...PAUSE,
      cards: [{ ...PAUSE.cards[1] }, { taskKey: 'AGT-3', failedAt: '2026-12-27T11:20:00Z', reason: 'disk full' }] });
    fixture.detectChanges();
    expect(element.querySelectorAll('li')[0]).toBe(second);
  });

  it('asks for the resume once and blocks the button while an action runs', () => {
    const { fixture, button } = mount(PAUSE, '2026-12-27T11:21:00Z');
    let resumed = 0;
    fixture.componentInstance.resumed.subscribe(() => resumed++);
    button.click();
    expect(resumed).toBe(1);
    fixture.componentRef.setInput('busy', 'resume');
    fixture.detectChanges();
    expect(button.disabled).toBe(true);
    expect(button.textContent).toContain('Resuming…');
  });
});
