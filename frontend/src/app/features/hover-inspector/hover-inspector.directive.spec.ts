import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import type { TokenAnalysisCardDetail } from '../../domain/tokens/token-analysis.model';
import { HoverInspectorDirective } from './hover-inspector.directive';
import type { HoverInspectorTarget } from './hover-inspector.model';

@Component({
  standalone: true,
  imports: [HoverInspectorDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './hover-inspector.directive.spec.html',
})
class HostComponent {
  readonly a = signal<HoverInspectorTarget | null>({
    kind: 'card', project: 'Studio', jobId: 'job-1', label: 'AGT-1', taskType: 'feature', fallback: null,
  });
  readonly b = signal<HoverInspectorTarget | null>({ kind: 'decision', id: 'DEC-AGT-12' });
}

const DETAIL: TokenAnalysisCardDetail = {
  card: {
    project: 'Studio', jobId: 'job-1', key: 'AGT-1', title: 't', state: null, taskType: 'feature', tags: [],
    outcome: 'integrated', rounds: 1, inFlight: false, firstActivity: null, lastActivity: null,
    totalTokens: 194_000, costUsd: 1.42, costComplete: true,
    slices: [{
      kind: 'coding', model: 'claude-opus-4-7', level: 'high', cli: 'claude', host: 'h', day: 'd',
      input: 32_000, output: 16_000, cacheRead: 140_000, cacheWrite: 6_000, reasoning: null, costUsd: 1.42, priced: true, calls: 14,
    }],
  },
  events: [],
  freshness: { status: 'complete' },
  disclaimer: '',
};

function panel(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-testid="hover-inspector"]');
}

describe('HoverInspectorDirective', () => {
  let fixture: ComponentFixture<HostComponent>;
  let http: HttpTestingController;
  const chip = (id: string) => fixture.nativeElement.querySelector(`[data-testid="${id}"]`) as HTMLElement;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [HostComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    fixture = TestBed.createComponent(HostComponent);
    fixture.detectChanges();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    fixture.destroy();
    TestBed.inject(ModalStackService).clearForTest();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  function flushCard(): void {
    http.expectOne('/api/projects/Studio/token-usage/analysis/cards/job-1').flush(DETAIL);
    http.expectOne(request => request.url === '/api/workspace/tokens/analysis').flush({ cards: [] });
  }

  it('opens on hover after the intent delay and loads the card breakdown', async () => {
    vi.useFakeTimers();
    chip('chip-a').dispatchEvent(new MouseEvent('mouseenter'));
    vi.advanceTimersByTime(HoverInspectorDirective.OPEN_DELAY_MS - 1);
    expect(panel()).toBeNull();
    vi.advanceTimersByTime(1);
    expect(panel()).not.toBeNull();
    expect(panel()?.querySelector('[data-testid="hover-inspector-loading"]')).not.toBeNull();

    flushCard();
    fixture.detectChanges();
    await fixture.whenStable();
    expect(panel()?.querySelector('[data-testid="hover-inspector-total"]')?.textContent).toContain('194.0k tok · $1.42');
    expect(panel()?.querySelector('[data-testid="hover-inspector-cache-share"]')?.textContent).toContain('79%');
    expect(chip('chip-a').getAttribute('aria-expanded')).toBe('true');
    expect(chip('chip-a').getAttribute('aria-controls')).toBe(panel()?.id);
    expect(panel()?.closest('.studio-overlay-root'), 'portaled into the body overlay root').not.toBeNull();

    chip('chip-a').dispatchEvent(new MouseEvent('mouseleave'));
    vi.advanceTimersByTime(HoverInspectorDirective.CLOSE_DELAY_MS);
    expect(panel()).toBeNull();
    fixture.detectChanges();
    expect(chip('chip-a').getAttribute('aria-expanded')).toBe('false');
  });

  it('keeps the loaded data for the page: a second open does not fetch again', async () => {
    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    flushCard();
    chip('chip-a').dispatchEvent(new FocusEvent('focusout'));
    await new Promise(resolve => setTimeout(resolve, HoverInspectorDirective.CLOSE_DELAY_MS + 10));
    expect(panel()).toBeNull();

    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    fixture.detectChanges();
    await fixture.whenStable();
    http.expectNone('/api/projects/Studio/token-usage/analysis/cards/job-1');
    expect(panel()?.querySelector('[data-testid="hover-inspector-total"]')).not.toBeNull();
  });

  it('opens on keyboard focus, closes on Escape and returns focus to the chip without reopening', () => {
    const anchor = chip('chip-a');
    anchor.focus();
    expect(panel()).not.toBeNull();
    flushCard();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    expect(panel()).toBeNull();
    expect(document.activeElement).toBe(anchor);
    anchor.dispatchEvent(new FocusEvent('focusin'));
    expect(panel(), 'focus restored by Escape does not reopen').toBeNull();
  });

  it('keeps one inspector open at a time', () => {
    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    flushCard();
    chip('chip-b').dispatchEvent(new FocusEvent('focusin'));
    http.expectOne('/api/decision-records/DEC-AGT-12');

    const open = document.querySelectorAll('[data-testid="hover-inspector"]');
    expect(open).toHaveLength(1);
    expect(open[0].getAttribute('data-inspector-kind')).toBe('decision');
    fixture.detectChanges();
    expect(chip('chip-a').getAttribute('aria-expanded')).toBe('false');
  });

  it('closes when its target changes to another object', () => {
    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    flushCard();
    fixture.componentInstance.a.set({ kind: 'decision', id: 'DEC-AGT-1' });
    fixture.detectChanges();
    expect(panel()).toBeNull();
  });

  it('closes on an outside pointer down but not on one inside the popover', () => {
    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    flushCard();
    panel()!.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    expect(panel()).not.toBeNull();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    expect(panel()).toBeNull();
  });

  it('stays open while a scroll keeps the chip in view and closes once it scrolled away', () => {
    let top = 100;
    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      const y = this.getAttribute('data-testid') === 'chip-a' ? top : 0;
      return { left: 10, top: y, width: 64, height: 22, right: 74, bottom: y + 22, x: 10, y, toJSON: () => ({}) } as DOMRect;
    });
    chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
    flushCard();

    // Focus scrolling the chip into its lane must not close the popover.
    document.dispatchEvent(new Event('scroll'));
    expect(panel()).not.toBeNull();

    top = -200;
    document.dispatchEvent(new Event('scroll'));
    expect(panel()).toBeNull();
  });

  describe('placement', () => {
    function stubLayout(viewport: { width: number; height: number }, anchor: { left: number; top: number }): void {
      vi.spyOn(window, 'innerWidth', 'get').mockReturnValue(viewport.width);
      vi.spyOn(window, 'innerHeight', 'get').mockReturnValue(viewport.height);
      const rect = (left: number, top: number, width: number, height: number) =>
        ({ left, top, width, height, right: left + width, bottom: top + height, x: left, y: top, toJSON: () => ({}) }) as DOMRect;
      vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
        if (this.getAttribute('data-testid') === 'hover-inspector') return rect(0, 0, Math.min(360, viewport.width - 16), 320);
        if (this.getAttribute('data-testid') === 'chip-a') return rect(anchor.left, anchor.top, 64, 22);
        return rect(0, 0, 0, 0);
      });
    }

    async function placed(): Promise<{ left: number; top: number; width: number; height: number }> {
      chip('chip-a').dispatchEvent(new FocusEvent('focusin'));
      flushCard();
      await Promise.resolve();
      const element = panel()!;
      const rect = element.getBoundingClientRect();
      return { left: parseFloat(element.style.left), top: parseFloat(element.style.top), width: rect.width, height: rect.height };
    }

    const cases = [
      { name: '1440 px, chip at the bottom right corner', viewport: { width: 1440, height: 900 }, anchor: { left: 1400, top: 870 } },
      { name: '1440 px, chip at the top left corner', viewport: { width: 1440, height: 900 }, anchor: { left: 0, top: 0 } },
      { name: '390 px, chip at the right edge', viewport: { width: 390, height: 844 }, anchor: { left: 350, top: 400 } },
      { name: '390 px, chip at the bottom left corner', viewport: { width: 390, height: 844 }, anchor: { left: 4, top: 820 } },
    ];

    for (const { name, viewport, anchor } of cases) {
      it(`stays inside the viewport at ${name}`, async () => {
        stubLayout(viewport, anchor);
        const box = await placed();
        const pad = HoverInspectorDirective.VIEWPORT_PADDING;
        expect(box.left).toBeGreaterThanOrEqual(pad);
        expect(box.top).toBeGreaterThanOrEqual(pad);
        expect(box.left + box.width).toBeLessThanOrEqual(viewport.width - pad);
        expect(box.top + box.height).toBeLessThanOrEqual(viewport.height - pad);
      });
    }

    it('opens below the chip, aligned to its start, when there is room', async () => {
      stubLayout({ width: 1440, height: 900 }, { left: 200, top: 100 });
      const box = await placed();
      expect(box).toMatchObject({ left: 200, top: 100 + 22 + HoverInspectorDirective.GAP });
      expect(panel()?.dataset['placement']).toBe('below');
    });
  });
});
