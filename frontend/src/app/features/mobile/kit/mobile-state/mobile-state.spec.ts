import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { MobileStateComponent } from './mobile-state';

describe('MobileStateComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function render(kind: string, message: string | null = null) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(MobileStateComponent);
    fixture.componentRef.setInput('kind', kind);
    fixture.componentRef.setInput('message', message);
    await fixture.whenStable();
    return { fixture, root: fixture.nativeElement as HTMLElement };
  }

  it('shows a loading skeleton as a status', async () => {
    const { root } = await render('loading');
    expect(root.querySelector('[role="status"]')?.textContent).toContain('Loading');
    expect(root.querySelectorAll('.m-skeleton')).toHaveLength(3);
  });

  it('shows the empty text', async () => {
    const { root } = await render('empty', 'No questions wait for you.');
    expect(root.querySelector('[data-testid="mobile-state-empty"]')?.textContent).toBe('No questions wait for you.');
  });

  it('offers Try again for an error and when offline', async () => {
    for (const kind of ['error', 'offline']) {
      const { fixture, root } = await render(kind);
      const retry = vi.fn();
      fixture.componentInstance.retry.subscribe(retry);
      expect(root.querySelector('[role="alert"]')?.textContent)
        .toContain(kind === 'offline' ? 'You are offline.' : 'This page could not be loaded.');
      root.querySelector<HTMLButtonElement>('[data-testid="mobile-state-retry"]')!.click();
      expect(retry).toHaveBeenCalledOnce();
      TestBed.resetTestingModule();
    }
  });
});
