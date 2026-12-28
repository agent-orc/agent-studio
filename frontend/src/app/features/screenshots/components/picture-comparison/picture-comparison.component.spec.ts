import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { PictureComparisonComponent } from './picture-comparison.component';
import type { PicturePair } from '../../models/picture-pairs.model';

function pair(overrides: Partial<PicturePair> = {}): PicturePair {
  return {
    view: 'Board', width: 1440, theme: 'light',
    before: { path: 'results/before.png', url: '/before.png', width: 1440, height: 900 },
    after: { path: 'results/after.png', url: '/after.png', width: 1440, height: 900 },
    marks: [
      { number: 1, rect: { x: 10, y: 20, width: 30, height: 5 }, before: 'Hidden', after: 'Visible' },
      { number: 2, rect: { x: 60, y: 20, width: 10, height: 5 }, before: 'Three rows', after: 'One row' },
    ],
    ...overrides,
  };
}

describe('PictureComparisonComponent', () => {
  let fixture: ComponentFixture<PictureComparisonComponent>;
  let host: HTMLElement;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    fixture = TestBed.createComponent(PictureComparisonComponent);
    host = fixture.nativeElement;
    document.body.append(host);
  });
  afterEach(() => host.remove());

  function show(...pairs: PicturePair[]): void {
    fixture.componentRef.setInput('pairs', pairs);
    fixture.detectChanges();
  }
  const get = (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  const all = (id: string) => [...host.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)];
  const sources = () => [...host.querySelectorAll('img')].map(image => image.getAttribute('src'));
  function click(id: string): void {
    get(id)!.click();
    fixture.detectChanges();
  }
  function key(name: string): KeyboardEvent {
    const event = new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true });
    get('picture-slider')!.dispatchEvent(event);
    fixture.detectChanges();
    return event;
  }
  const position = () => get('picture-slider')!.getAttribute('aria-valuenow');

  it('starts with the slider, half before and half after', () => {
    show(pair());
    expect(position()).toBe('50');
    expect(get('picture-layer-before')!.style.clipPath).toBe('inset(0 50% 0 0)');
    expect(get('picture-layer-after')!.style.clipPath).toBe('inset(0 0 0 50%)');
    expect(get('picture-layer-before')!.querySelector('img')!.getAttribute('src')).toBe('/before.png');
  });

  it('moves the divider with the keys and keeps them from the task pager', () => {
    const pager = vi.fn();
    document.addEventListener('keydown', pager);
    try {
      show(pair());
      expect(key('ArrowRight').defaultPrevented).toBe(true);
      expect(position()).toBe('52');
      key('ArrowLeft');
      key('ArrowLeft');
      expect(position()).toBe('48');
      key('Home');
      key('ArrowLeft');
      expect(position()).toBe('0');
      key('End');
      key('ArrowRight');
      expect(position()).toBe('100');
      expect(pager).not.toHaveBeenCalled();
      expect(key('Tab').defaultPrevented).toBe(false);
      expect(pager).toHaveBeenCalledTimes(1);
    } finally {
      document.removeEventListener('keydown', pager);
    }
  });

  it('follows the pointer only while it is pressed', () => {
    show(pair());
    const surface = get('picture-slider')!;
    let captured = false;
    surface.setPointerCapture = () => { captured = true; };
    surface.hasPointerCapture = () => captured;
    surface.getBoundingClientRect = () => ({ left: 100, width: 400 }) as DOMRect;
    const pointer = (type: string, clientX: number) => {
      surface.dispatchEvent(new PointerEvent(type, { clientX, button: 0, pointerId: 1, bubbles: true }));
      fixture.detectChanges();
    };
    pointer('pointermove', 200);
    expect(position()).toBe('50');
    pointer('pointerdown', 200);
    expect(position()).toBe('25');
    pointer('pointermove', 900);
    expect(position()).toBe('100');
  });

  it('shows both pictures side by side', () => {
    show(pair());
    click('picture-mode-side-by-side');
    expect(get('picture-slider')).toBeNull();
    expect(sources()).toEqual(['/before.png', '/after.png']);
    expect([...host.querySelectorAll('figcaption')].map(caption => caption.textContent)).toEqual(['Before', 'After']);
  });

  it('shows one picture after the other', () => {
    show(pair());
    click('picture-mode-one-by-one');
    expect(sources()).toEqual(['/before.png']);
    click('picture-stage-after');
    expect(sources()).toEqual(['/after.png']);
  });

  it('puts the marks on each picture and their texts below in the same order', () => {
    show(pair());
    click('picture-mode-side-by-side');
    const marks = all('picture-mark');
    expect(marks).toHaveLength(4);
    expect([marks[0].style.left, marks[0].style.top, marks[0].style.width, marks[0].style.height])
      .toEqual(['10%', '20%', '30%', '5%']);
    expect(all('picture-mark-text').map(row => row.textContent!.replace(/\s+/g, ' ').trim()))
      .toEqual(['1Before HiddenAfter Visible', '2Before Three rowsAfter One row']);
  });

  it('selects another pair and keeps it when the pairs are read again', () => {
    const phone = pair({ width: 390, marks: [], after: { path: 'results/phone.png', url: '/phone.png', width: 390, height: 800 } });
    show(pair(), phone);
    const select = get('picture-pair-select') as HTMLSelectElement;
    expect([...select.options].map(option => option.text)).toEqual(['Board · 1440 px · light', 'Board · 390 px · light']);
    select.value = select.options[1].value;
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(sources()).toContain('/phone.png');
    expect(get('picture-marks')).toBeNull();
    show(pair(), { ...phone });
    expect(sources()).toContain('/phone.png');
  });

  it('names a picture that could not be loaded and hides its marks', () => {
    show(pair());
    click('picture-mode-one-by-one');
    host.querySelector('img')!.dispatchEvent(new Event('error'));
    fixture.detectChanges();
    expect(get('picture-failed')!.textContent).toContain('results/before.png');
    expect(all('picture-mark')).toHaveLength(0);
  });

  it('renders nothing without a pair', () => {
    show();
    expect(host.children).toHaveLength(0);
  });
});
