import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { CardFocusService, type CardFocus } from './card-focus.service';
import { ChatComposerHandoffService } from './chat-composer-handoff.service';

const focus: CardFocus = { kind: 'line', task: 'AGT-1', tab: 'code', path: 'src/a.ts', line: '42', commit: 'a'.repeat(40) };

describe('CardFocusService', () => {
  it('names the line in words and gives it only to its own card', () => {
    const service = TestBed.inject(CardFocusService);
    expect(service.label()).toBeNull();
    service.set(focus);
    expect(service.label()).toBe('src/a.ts line 42 (commit aaaaaaaaaa)');
    service.set({ ...focus, line: 'old-7', commit: null });
    expect(service.label()).toBe('src/a.ts removed line 7');
    expect(service.focusOf('agt-1')?.line).toBe('old-7');
    expect(service.focusOf('AGT-2')).toBeNull();
    expect(service.focusOf(null)).toBeNull();
  });

  it('opens the chat only while a line is selected', () => {
    const service = TestBed.inject(CardFocusService);
    const { opened } = TestBed.inject(ChatComposerHandoffService);
    service.ask();
    expect(opened()).toBe(0);
    service.set(focus);
    service.ask();
    expect(opened()).toBe(1);
  });

  it('keeps the questions of a line with their file and card', () => {
    const service = TestBed.inject(CardFocusService);
    service.recordQuestion(focus, 'Why?');
    service.recordQuestion(focus, 'And now?');
    service.recordQuestion({ ...focus, path: 'src/b.ts' }, 'Other file');
    service.recordQuestion({ ...focus, task: 'AGT-2' }, 'Other card');
    expect([...service.questionsOf('AGT-1', 'src/a.ts')]).toEqual([['42', ['Why?', 'And now?']]]);
  });
});
