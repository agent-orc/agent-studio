import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { TreeRowComponent } from './tree-row.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('TreeRowComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('marks the active row with the unified modifier + aria-current', () => {
    // Guards the shared active side-menu contract: the `active` input drives
    // the `.tree-row--active` class (painted with tint and contrast only) and
    // the caller-supplied `aria-current` lands on
    // the row button so assistive tech announces the current destination.
    TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.componentRef.setInput('label', 'Overview');
    fixture.componentRef.setInput('active', true);
    fixture.componentRef.setInput('ariaCurrent', 'page');
    fixture.detectChanges();

    const btn = (fixture.nativeElement as HTMLElement).querySelector('button.tree-row')!;
    expect(btn.classList.contains('tree-row--active')).toBe(true);
    expect(btn.getAttribute('aria-current')).toBe('page');

    fixture.componentRef.setInput('active', false);
    fixture.componentRef.setInput('ariaCurrent', null);
    fixture.detectChanges();
    expect(btn.classList.contains('tree-row--active')).toBe(false);
    expect(btn.getAttribute('aria-current')).toBeNull();
  });

  it('starts the aria-label with the visible label and count, glyph letter excluded (AGT-3835)', async () => {
    TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.componentRef.setInput('label', 'Dossiers');
    fixture.componentRef.setInput('glyphChar', 'D');
    fixture.componentRef.setInput('count', 6);
    fixture.componentRef.setInput('ariaLabel', 'Dossiers, 6 dossiers');
    fixture.detectChanges();
    await fixture.whenStable();

    const row = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('button.tree-row')!;
    expect(row.textContent!.replace(/\s+/g, ' ').trim()).toBe('Dossiers 6');
    expect(row.getAttribute('aria-label')).toBe('Dossiers, 6 dossiers');
    fixture.componentRef.setInput('ariaLabel', 'Open Dossiers');
    fixture.detectChanges();
    await fixture.whenStable();
    expect(row.getAttribute('aria-label')).toBe('Dossiers 6, Open Dossiers');
  });

  it('keeps the aria-label when it starts with the visibleName, row metadata aside (AGT-3835)', async () => {
    TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.componentRef.setInput('label', 'Runner: fresh start');
    fixture.componentRef.setInput('meta', '21.07.2026');
    fixture.componentRef.setInput('ariaLabel', 'Runner: fresh start, inherited');
    fixture.detectChanges();
    await fixture.whenStable();

    const row = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('button.tree-row')!;
    expect(row.getAttribute('aria-label')).toBe('Runner: fresh start 21.07.2026, Runner: fresh start, inherited');
    fixture.componentRef.setInput('visibleName', 'Runner: fresh start');
    fixture.detectChanges();
    await fixture.whenStable();
    expect(row.textContent).toContain('21.07.2026');
    expect(row.getAttribute('aria-label')).toBe('Runner: fresh start, inherited');
  });

  it('can reserve chevron and glyph columns for iconless rows', () => {
    TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.componentRef.setInput('label', 'Iconless');
    fixture.componentRef.setInput('reserveChevron', true);
    fixture.componentRef.setInput('reserveGlyph', true);
    fixture.detectChanges();

    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('.tree-row__chev--placeholder')).toBeTruthy();
    expect(host.querySelector('.tree-row__glyph-icon--placeholder')).toBeTruthy();
    expect(host.textContent).toContain('Iconless');
  });

  it('discloses the complete label context through the shared tooltip', () => {
    vi.useFakeTimers();
    TestBed.configureTestingModule({
      imports: [TreeRowComponent],
      providers: [provideZonelessChangeDetection()],
    });
    const fixture = TestBed.createComponent(TreeRowComponent);
    fixture.componentRef.setInput('label', 'A long project name');
    fixture.componentRef.setInput('tooltip', 'A long project name\n3 open tasks');
    fixture.componentRef.setInput('tooltipTestId', 'tree-row-tooltip');
    fixture.detectChanges();

    const button = (fixture.nativeElement as HTMLElement).querySelector<HTMLButtonElement>('button')!;
    button.dispatchEvent(new MouseEvent('mouseenter'));
    vi.advanceTimersByTime(300);

    const tooltip = document.querySelector<HTMLElement>('[data-testid="tree-row-tooltip"]');
    expect(tooltip?.textContent).toBe('A long project name\n3 open tasks');
    expect(button.getAttribute('aria-describedby')).toBe(tooltip?.id);
    fixture.destroy();
    vi.useRealTimers();
  });
});
