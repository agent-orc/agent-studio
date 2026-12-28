import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { StatusbarItemComponent } from './statusbar-item.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('StatusbarItemComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusbarItemComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusbarItemComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('reflects the active input as the pressed class + aria-pressed', async () => {
    await TestBed.configureTestingModule({
      imports: [StatusbarItemComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(StatusbarItemComponent);
    fixture.componentRef.setInput('label', 'Usage');
    fixture.detectChanges();

    const button = fixture.nativeElement.querySelector('button.statusbar__item') as HTMLButtonElement;
    expect(button).toBeTruthy();
    expect(button.classList.contains('statusbar__item--active')).toBe(false);
    expect(button.getAttribute('aria-pressed')).toBe('false');

    fixture.componentRef.setInput('active', true);
    fixture.detectChanges();
    expect(button.classList.contains('statusbar__item--active')).toBe(true);
    expect(button.getAttribute('aria-pressed')).toBe('true');
  });
});
