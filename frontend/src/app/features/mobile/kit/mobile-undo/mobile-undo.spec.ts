import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { MOBILE_UNDO_MS, MobileUndoComponent } from './mobile-undo';

describe('MobileUndoComponent', () => {
  let fixture: ComponentFixture<MobileUndoComponent>;
  let send: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.useFakeTimers();
    send = vi.fn();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(MobileUndoComponent);
    fixture.componentRef.setInput('message', 'Answer sent');
    fixture.componentRef.setInput('send', send);
    fixture.detectChanges();
  });

  afterEach(() => {
    TestBed.resetTestingModule();
    vi.useRealTimers();
  });

  it('shows the text and Undo', () => {
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="mobile-undo"]')?.textContent).toContain('Answer sent');
    expect(root.querySelector('[data-testid="mobile-undo-button"]')?.textContent?.trim()).toBe('Undo');
  });

  it('sends the action after five seconds, once', () => {
    const sent = vi.fn();
    fixture.componentInstance.sent.subscribe(sent);
    vi.advanceTimersByTime(MOBILE_UNDO_MS - 1);
    expect(send).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1);
    expect(send).toHaveBeenCalledOnce();
    expect(sent).toHaveBeenCalledOnce();
    fixture.destroy();
    expect(send).toHaveBeenCalledOnce();
  });

  it('sends the action when the person leaves the page', () => {
    fixture.destroy();
    expect(send).toHaveBeenCalledOnce();
    vi.advanceTimersByTime(MOBILE_UNDO_MS);
    expect(send).toHaveBeenCalledOnce();
  });

  it('sends the action when the browser hides the page', () => {
    window.dispatchEvent(new Event('pagehide'));
    expect(send).toHaveBeenCalledOnce();
    fixture.destroy();
    expect(send).toHaveBeenCalledOnce();
  });

  it('does not send the action after Undo', () => {
    const undone = vi.fn();
    fixture.componentInstance.undone.subscribe(undone);
    (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('[data-testid="mobile-undo-button"]')!.click();
    expect(undone).toHaveBeenCalledOnce();
    vi.advanceTimersByTime(MOBILE_UNDO_MS);
    fixture.destroy();
    expect(send).not.toHaveBeenCalled();
  });
});
