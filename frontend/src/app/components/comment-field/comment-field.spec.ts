import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { CommentFieldComponent } from './comment-field';

const LINE = 20;

describe('CommentFieldComponent', () => {
  /** jsdom has no layout: every line of the text is one row of 20 px. */
  async function mount(value = '') {
    vi.spyOn(HTMLTextAreaElement.prototype, 'scrollHeight', 'get').mockImplementation(function (this: HTMLTextAreaElement) {
      return Math.max(this.rows, this.value.split('\n').length) * LINE;
    });
    vi.spyOn(window, 'getComputedStyle').mockReturnValue({ lineHeight: `${LINE}px`, paddingTop: '0px', paddingBottom: '0px' } as CSSStyleDeclaration);
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(CommentFieldComponent);
    fixture.componentRef.setInput('value', value);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    return { fixture, host, area: host.querySelector('textarea')! };
  }

  afterEach(() => vi.restoreAllMocks());

  const lines = (count: number) => Array.from({ length: count }, (_, index) => `Line ${index + 1}`).join('\n');

  it('is labelled Comment, says what to write and opens with four rows', async () => {
    const { host, area } = await mount();
    expect(area.labels![0].querySelector('span')!.textContent).toBe('Comment');
    expect(host.querySelector(`#${area.getAttribute('aria-describedby')}`)!.textContent).toBe('Say why, or what must be different.');
    expect(area.rows).toBe(4);
  });

  it('grows with the text to twelve rows, scrolls after that and shrinks again', async () => {
    const { fixture, area } = await mount();
    const written: string[] = [];
    fixture.componentInstance.valueChange.subscribe(text => written.push(text));
    for (const [count, rows, overflow] of [[7, 7, 'hidden'], [12, 12, 'hidden'], [30, 12, 'auto'], [2, 4, 'hidden']] as const) {
      area.value = lines(count);
      area.dispatchEvent(new Event('input'));
      expect([area.rows, area.style.overflowY]).toEqual([rows, overflow]);
    }
    expect(written).toHaveLength(4);
  });

  it('fits a text that comes from outside', async () => {
    const { fixture, area } = await mount(lines(6));
    expect(area.rows).toBe(6);
    fixture.componentRef.setInput('value', lines(9));
    await fixture.whenStable();
    expect(area.rows).toBe(9);
  });
});
