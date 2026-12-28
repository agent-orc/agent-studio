import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { CommentFieldComponent } from './comment-field';

const LINE = 20;

/** jsdom has no layout: the text has one line per line break, and the box shows `rows` of them. */
function layout(field: HTMLTextAreaElement): void {
  Object.defineProperty(field, 'clientHeight', { configurable: true, get: () => field.rows * LINE });
  Object.defineProperty(field, 'scrollHeight', { configurable: true, get: () => Math.max(field.rows, field.value.split('\n').length) * LINE });
}

describe('CommentFieldComponent', () => {
  async function mount() {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(CommentFieldComponent);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const field = host.querySelector('textarea')!;
    layout(field);
    return { fixture, host, field };
  }
  const lines = (count: number) => Array.from({ length: count }, (_, index) => `Line ${index + 1}`).join('\n');

  it('is labelled Comment, says what to write and starts with four rows', async () => {
    const { host, field } = await mount();
    expect(field.labels![0].textContent!.trim()).toBe('Comment');
    expect(host.querySelector('#' + field.getAttribute('aria-describedby'))!.textContent).toBe('Say why, or what must be different.');
    expect(field.rows).toBe(4);
  });

  it('grows with the text to twelve rows and shrinks again', async () => {
    const { fixture, field } = await mount();
    const written: string[] = [];
    fixture.componentInstance.valueChange.subscribe(value => written.push(value));
    for (const [count, rows] of [[3, 4], [7, 7], [12, 12], [30, 12], [5, 5], [1, 4]]) {
      field.value = lines(count);
      field.dispatchEvent(new Event('input'));
      expect(field.rows, `${count} lines`).toBe(rows);
    }
    expect(written.at(-1)).toBe('Line 1');
  });

  it('keeps the space just typed while the host stores the text without it', async () => {
    const { fixture, field } = await mount();
    fixture.componentInstance.valueChange.subscribe(value => fixture.componentRef.setInput('value', value.trim()));
    for (const typed of ['The office is ', 'The office is closed ', 'The office is closed on']) {
      field.value = typed;
      field.dispatchEvent(new Event('input'));
      await fixture.whenStable();
      expect(field.value).toBe(typed);
    }
    fixture.componentRef.setInput('value', '');
    await fixture.whenStable();
    expect(field.value).toBe('');
  });

  it('fits a text that comes from outside', async () => {
    const { fixture, field } = await mount();
    fixture.componentRef.setInput('value', lines(9));
    await fixture.whenStable();
    expect(field.rows).toBe(9);
  });
});
