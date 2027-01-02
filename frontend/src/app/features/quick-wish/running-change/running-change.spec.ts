import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RunningChangeComponent } from './running-change';

const at = '2026-12-27T09:00:00Z';
const card = { key: 'WEB-1', title: 'Choose a trip', quick: { target: 'beta', at } };
const live = { atUtc: '2026-12-27T09:03:18Z', address: 'https://beta.example.org' };
const check = { pictures: [{ name: 'wide.png', width: 1440 }, { name: 'small.png', width: 390 }] };

describe('RunningChangeComponent', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({ imports: [RunningChangeComponent], providers: [provideHttpClient(), provideHttpClientTesting()] });
  });
  afterEach(() => {
    vi.restoreAllMocks();
    TestBed.inject(HttpTestingController).verify();
  });

  function show(state: string, extra = {}) {
    const fixture = TestBed.createComponent(RunningChangeComponent);
    const record = state.includes('-ready') || state.includes('-progress') ? null
      : { cardKey: card.key, target: 'beta', state, states: [{ state, atUtc: at }], ...extra };
    fixture.componentRef.setInput('item', { card: { ...card, state }, record, above: ['WEB-2', 'WEB-3'], restartsOnUndo: false });
    fixture.componentRef.setInput('project', 'Website');
    fixture.detectChanges();
    return fixture;
  }

  it.each([['2-ready', 'Waiting'], ['3-progress', 'Coding'], ['waiting', 'Waiting'], ['prepared', 'Short check'],
    ['checking', 'Short check'], ['check-green', 'Short check'], ['live', 'Live'], ['tested', 'All tests']])(
    '%s marks the current step', (state, step) => {
      const fixture = show(state);
      expect(fixture.nativeElement.querySelector('[aria-current="step"]').textContent).toBe(step);
    });

  it('announces the current server step once and clears it after the switch', () => {
    const fixture = show('check-green', { server: true });
    const view = fixture.componentInstance;
    const status = fixture.nativeElement.querySelector('[aria-live="polite"]') as HTMLElement;
    for (const [step, text] of [['trial', 'Trial start'], ['waiting', 'Waiting for a quiet moment'], ['restart', 'Restart']]) {
      fixture.componentRef.setInput('item', { ...view.item(), record: { ...view.record(), job: { state: 'switching', step } } });
      fixture.detectChanges();
      expect(status.textContent.trim()).toBe(text);
      expect(fixture.nativeElement.querySelector('[aria-current="step"]').textContent).toBe('Switch');
    }
    fixture.componentRef.setInput('item', { ...view.item(), record: { ...view.record(), state: 'live', live,
      job: { state: 'succeeded', step: 'restart' } } });
    fixture.detectChanges();
    expect(status.textContent.trim()).toBe('Live');
    expect(fixture.nativeElement.querySelector('[aria-current="step"]').textContent).toBe('Live');
  });

  it('removes the live marker and the Undo warning while restoring the previous server', () => {
    const fixture = show('live', { server: true, live });
    const view = fixture.componentInstance;
    fixture.componentRef.setInput('item', { ...view.item(), restartsOnUndo: true });
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const undo = host.querySelector('button')!;
    expect(undo.previousElementSibling?.textContent).toContain('Undo restarts Studio');
    fixture.componentRef.setInput('item', { ...view.item(), record: { ...view.record(), reason: 'Undo by Alex',
      job: { state: 'switching', step: 'restart' } } });
    fixture.detectChanges();
    expect(host.querySelector('[aria-live="polite"]')?.textContent.trim()).toBe('Restart');
    expect(host.querySelector('[aria-current="step"]')).toBeNull();
    expect(host.textContent).not.toContain('Undo restarts Studio');
    expect(undo.disabled).toBe(true);
  });

  it.each(['refused', 'check-red'])('%s keeps the card and the reason', state => {
    const element = show(state, { reason: 'Missing page' }).nativeElement;
    expect(element.textContent).toContain('This became a normal card');
    expect(element.textContent).toContain('Missing page');
    expect(element.querySelector('a').getAttribute('href')).toBe('#/tasks/WEB-1');
  });

  it('stops at Live, opens both pictures, names the stack and asks once before Undo', () => {
    const fixture = show('live', { live, check });
    const view = fixture.componentInstance;
    const element = fixture.nativeElement as HTMLElement;
    view.now.set(Date.parse('2026-12-27T09:20:00Z'));
    expect(view.elapsed()).toBe('3:18');
    expect(element.querySelectorAll('img')).toHaveLength(2);
    expect(element.querySelector('img')?.src).toContain('WEB-1/pictures/wide.png');
    expect(element.querySelector('a[href="https://beta.example.org"]')).toBeTruthy();
    expect(element.textContent).toContain('WEB-2, WEB-3');
    const question = vi.spyOn(window, 'confirm').mockReturnValue(true);
    element.querySelector('button')!.click();
    expect(question).toHaveBeenCalledOnce();
    expect(question).toHaveBeenCalledWith(expect.stringContaining('WEB-2, WEB-3'));
    const request = TestBed.inject(HttpTestingController).expectOne({ method: 'POST', url: '/api/projects/Website/deploy/quick-changes/WEB-1/undo' });
    expect(request.request.body).toEqual({ above: ['WEB-2', 'WEB-3'] });
    request.flush({});
  });

  it('asks again with the refreshed keys after a conflict', () => {
    const fixture = show('live', { live });
    const view = fixture.componentInstance;
    const question = vi.spyOn(window, 'confirm').mockReturnValue(true);
    const refresh = vi.spyOn(view.refresh, 'emit');
    const http = TestBed.inject(HttpTestingController);
    view.undo();
    http.expectOne(request => request.method === 'POST').flush({ message: 'Review the changes again.' },
      { status: 409, statusText: 'Conflict' });
    expect(refresh).toHaveBeenCalledOnce();
    fixture.componentRef.setInput('item', { ...view.item(), above: ['WEB-4'] });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Undo also takes back WEB-4.');
    view.undo();
    expect(question).toHaveBeenLastCalledWith(expect.stringContaining('WEB-4'));
    const retry = http.expectOne(request => request.method === 'POST');
    expect(retry.request.body).toEqual({ above: ['WEB-4'] });
    retry.flush({});
  });

  it('clears a lost Undo response when the live snapshot confirms the rollback', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true);
    const fixture = show('live', { live });
    const view = fixture.componentInstance;
    view.undo();
    TestBed.inject(HttpTestingController).expectOne(request => request.method === 'POST').error(new ProgressEvent('offline'));
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role="alert"]')).toBeTruthy();
    fixture.componentRef.setInput('item', { ...view.item(), record: { ...view.record(), reason: 'Undone by Alex' } });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('Undo in progress');
    expect(fixture.nativeElement.querySelector('[role="alert"]')).toBeNull();
  });

  it('leaves the live change alone on Cancel', () => {
    vi.spyOn(window, 'confirm').mockReturnValue(false);
    show('live', { live }).nativeElement.querySelector('button').click();
    TestBed.inject(HttpTestingController).expectNone(request => request.method === 'POST');
  });
});
