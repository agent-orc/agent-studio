import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { MoreOptionsComponent } from './more-options.component';

describe('MoreOptionsComponent', () => {
  it('shows the current values while closed and the fields once open', () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(MoreOptionsComponent);
    fixture.componentRef.setInput('summary', 'main, local host, Claude Code');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const button = host.querySelector('button')!;
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(button.textContent).toContain('main, local host, Claude Code');
    expect(host.querySelector('[data-testid="more-options-body"]')).toBeNull();
    button.click();
    fixture.detectChanges();
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(host.querySelector('[data-testid="more-options-summary"]')).toBeNull();
    expect(host.querySelector('[data-testid="more-options-body"]')).not.toBeNull();
  });
});
