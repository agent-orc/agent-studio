import { HttpErrorResponse } from '@angular/common/http';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { describe, expect, it } from 'vitest';
import type { LookMember } from '../../models/look-draft';
import type { SampleResult } from '../../models/look-samples';
import { LookService } from '../../services/look.service';
import { LookSamplesComponent } from './look-samples';

const ROWAN: LookMember = { id: 'TMI-1', name: 'Rowan', role: 'Chief of staff', roleId: 'chief-of-staff', place: 0 };
const CASEY: LookMember = { ...ROWAN, id: 'TMI-2', name: 'Casey' };
const RESULT: SampleResult = {
  tokens: 4_380,
  samples: [
    { question: 'How is the deploy?', facts: '3 of 212 tests fail.', current: { text: '3 of 212 fail.', error: null }, draft: { text: 'A few fail.', error: null },
      comparison: { sameFacts: false, missingInCurrent: [], missingInDraft: ['3', '212'] } },
    { question: 'Is there anything I have to do?', facts: 'Nothing to do.', current: { text: 'Nothing.', error: null }, draft: { text: null, error: 'time-limit' }, comparison: null },
  ],
};

async function setup() {
  const stored = signal<Record<string, string>>({ 'TMI-1': 'Calm.' });
  const tries: { member: string; voice: string; answer: Subject<SampleResult> }[] = [];
  const look = {
    storedVoice: (member: string) => stored()[member] ?? '',
    samples: (member: string, voice: string) => {
      const answer = new Subject<SampleResult>();
      tries.push({ member, voice, answer });
      return answer;
    },
  };
  await TestBed.configureTestingModule({
    imports: [LookSamplesComponent],
    providers: [provideZonelessChangeDetection(), { provide: LookService, useValue: look }],
  }).compileComponents();
  const fixture = TestBed.createComponent(LookSamplesComponent);
  const show = async (member: LookMember, voice: string) => {
    fixture.componentRef.setInput('member', member);
    fixture.componentRef.setInput('voice', voice);
    await fixture.whenStable();
  };
  await show(ROWAN, 'Warm.');
  const host = fixture.nativeElement as HTMLElement;
  const find = (id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  return {
    fixture, stored, tries, show, find,
    button: find('look-try') as HTMLButtonElement,
    rows: () => [...host.querySelectorAll('article')],
    text: (id: string) => find(id)?.textContent?.trim(),
  };
}

describe('LookSamplesComponent', () => {
  it('has nothing to compare while the style text is the saved one', async () => {
    const { button, find, show, tries } = await setup();
    expect(button.disabled).toBe(false);
    expect(tries, 'opening the page asks no model').toEqual([]);
    await show(ROWAN, 'Calm.');
    expect(button.disabled).toBe(true);
    expect(button.getAttribute('aria-describedby')).toBe(find('look-samples-same')?.id);
  });

  it('is busy during a try, then shows the answers, the tokens and what is missing', async () => {
    const { button, fixture, find, rows, text, tries } = await setup();
    button.click();
    await fixture.whenStable();
    expect(button.disabled).toBe(true);
    expect(button.getAttribute('aria-busy')).toBe('true');
    expect(text('look-samples-asking')).toBe('Rowan is answering. This takes up to 60 seconds.');
    expect(tries.map(({ member, voice }) => [member, voice])).toEqual([['TMI-1', 'Warm.']]);

    tries[0]!.answer.next(RESULT);
    await fixture.whenStable();
    expect(button.disabled).toBe(false);
    expect(find('look-samples-asking')).toBeNull();
    expect(text('look-samples-tokens')).toBe('This try used 4,380 tokens. Answers that took longer than 60 seconds are not counted.');
    expect(rows()).toHaveLength(2);
    expect(rows()[0]!.textContent).toContain('New tone leaves out: 3, 212.');
    expect(rows()[1]!.textContent).toContain('No answer within 60 seconds.');
    expect(rows()[1]!.textContent).toContain('Not compared');
  });

  it('says nothing about uncounted answers when none ran over the time limit', async () => {
    const { button, fixture, text, tries } = await setup();
    button.click();
    const failed = RESULT.samples.map(sample => ({ ...sample, draft: sample.draft.error ? { text: null, error: 'model-failed' } : sample.draft }));
    tries[0]!.answer.next({ ...RESULT, samples: failed });
    await fixture.whenStable();
    expect(text('look-samples-tokens')).toBe('This try used 4,380 tokens.');
  });

  it('keeps the rows when the draft changes and drops them for another member or a new saved tone', async () => {
    const { button, find, fixture, rows, show, stored, tries } = await setup();
    button.click();
    tries[0]!.answer.next(RESULT);
    await fixture.whenStable();
    const before = rows();
    expect(find('look-samples-changed')).toBeNull();

    await show(ROWAN, 'Dry.');
    expect(find('look-samples-changed')).not.toBeNull();
    expect(rows().every((row, at) => row === before[at]), 'the same elements').toBe(true);

    await show(CASEY, 'Dry.');
    expect(rows()).toEqual([]);
    await show(ROWAN, 'Dry.');
    expect(rows()).toHaveLength(2);

    stored.set({ 'TMI-1': 'Warm.' });
    await fixture.whenStable();
    expect(rows()).toEqual([]);
  });

  it('says why a try was refused and can ask again', async () => {
    const { button, fixture, rows, text, tries } = await setup();
    button.click();
    tries[0]!.answer.error(new HttpErrorResponse({ status: 409, error: { error: 'samples-running', message: 'Your last try is still running.' } }));
    await fixture.whenStable();
    expect(text('look-samples-problem')).toBe('There are no answers. Your last try is still running.');
    expect(rows()).toEqual([]);
    button.click();
    expect(tries).toHaveLength(2);
  });

  it('ends the request when the page closes', async () => {
    const { button, fixture, tries } = await setup();
    button.click();
    expect(tries[0]!.answer.observed).toBe(true);
    fixture.destroy();
    expect(tries[0]!.answer.observed).toBe(false);
  });
});
