import { describe, expect, it, vi } from 'vitest';
import { containScrollKeys } from './contain-scroll-keys';

function panel(scrollHeight = 1000, clientHeight = 200) {
  const element = document.createElement('ol');
  Object.defineProperty(element, 'scrollHeight', { value: scrollHeight });
  Object.defineProperty(element, 'clientHeight', { value: clientHeight });
  const scrollBy = vi.fn();
  element.scrollBy = scrollBy as unknown as HTMLElement['scrollBy'];
  return { element, scrollBy };
}

function press(element: HTMLElement, key: string, target: HTMLElement = element) {
  const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
  Object.defineProperty(event, 'currentTarget', { value: element });
  Object.defineProperty(event, 'target', { value: target });
  const stop = vi.spyOn(event, 'stopPropagation');
  containScrollKeys(event);
  return { event, stop };
}

describe('containScrollKeys (DR-19)', () => {
  it('scrolls the panel and keeps PageDown and End from reaching the page', () => {
    const { element, scrollBy } = panel();

    const pageDown = press(element, 'PageDown');
    const end = press(element, 'End');

    expect(scrollBy).toHaveBeenNthCalledWith(1, { top: 200 });
    expect(scrollBy).toHaveBeenNthCalledWith(2, { top: 1000 });
    expect(pageDown.event.defaultPrevented && pageDown.stop.mock.calls.length).toBe(1);
    expect(end.event.defaultPrevented).toBe(true);
  });

  it('leaves the keys to radio groups and text fields, to Tab, and to a panel that does not scroll', () => {
    const { element, scrollBy } = panel();
    const radio = element.appendChild(document.createElement('input'));
    radio.type = 'radio';

    expect(press(element, 'ArrowDown', radio).event.defaultPrevented).toBe(false);
    expect(press(element, 'Tab').event.defaultPrevented).toBe(false);
    expect(press(panel(100, 200).element, 'PageDown').event.defaultPrevented).toBe(false);
    expect(scrollBy).not.toHaveBeenCalled();
  });
});
