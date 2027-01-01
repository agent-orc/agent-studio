import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { MOBILE_MENU } from '../mobile-menu';
import { MobilePageComponent } from './mobile-page';

describe('MobilePageComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function render(inputs: Record<string, unknown>, menu = { open: vi.fn() }) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), { provide: MOBILE_MENU, useValue: menu }] });
    const fixture = TestBed.createComponent(MobilePageComponent);
    for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
    await fixture.whenStable();
    return { fixture, root: fixture.nativeElement as HTMLElement, menu };
  }

  it('shows the title, the line below it and the menu button', async () => {
    const { root, menu } = await render({ title: 'Decide', lead: '6 questions are waiting for you.' });
    expect(root.querySelector('h1')?.textContent).toBe('Decide');
    expect(root.querySelector('.m-lead')?.textContent).toBe('6 questions are waiting for you.');
    expect(root.querySelector('[data-testid="mobile-page-back"]')).toBeNull();
    expect(root.querySelector('[data-testid="mobile-usage"]')).not.toBeNull();
    root.querySelector<HTMLButtonElement>('[data-testid="mobile-menu-button"]')!.click();
    expect(menu.open).toHaveBeenCalledOnce();
  });

  it('offers a back button on a sub-page', async () => {
    const { fixture, root } = await render({ title: 'Should both servers form one cluster?', back: true, context: '1 of 6' });
    const back = vi.fn();
    fixture.componentInstance.backRequest.subscribe(back);
    expect(root.querySelector('.m-top')?.textContent).toContain('1 of 6');
    expect(root.querySelector('[data-testid="mobile-usage"]')).toBeNull();
    root.querySelector<HTMLButtonElement>('[data-testid="mobile-page-back"]')!.click();
    expect(back).toHaveBeenCalledOnce();
  });
});
