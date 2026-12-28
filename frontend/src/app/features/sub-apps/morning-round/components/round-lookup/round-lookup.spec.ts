import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { VoiceLookup } from '../../../../voice-conversation';
import { RoundLookupComponent } from './round-lookup';

const LOOKUP: VoiceLookup = {
  key: 7, question: 'Is it ready?', model: 'claude-sonnet-5-5', state: 'checking', startedAt: 1000, endedAt: null,
  step: null, stopping: false, result: null, error: null,
};

describe('RoundLookupComponent', () => {
  function setup(change: Partial<VoiceLookup>) {
    const fixture = TestBed.createComponent(RoundLookupComponent);
    fixture.componentRef.setInput('lookup', { ...LOOKUP, ...change });
    fixture.componentRef.setInput('now', 13_500);
    const stopped: number[] = [];
    fixture.componentInstance.stopLookup.subscribe(key => stopped.push(key));
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const text = (id: string) => host.querySelector(`[data-testid="morning-round-lookup${id}"]`)?.textContent.trim();
    return { host, text, stopped };
  }

  it('shows model, seconds and step while it runs, and offers Stop once', () => {
    const { host, text, stopped } = setup({ step: 'Reading FIX-1' });
    expect([text('-state'), text('-facts'), text('-step')]).toEqual(['Checking', 'sonnet 5.5, 12 seconds', 'Reading FIX-1']);
    host.querySelector('button')!.click();
    expect(stopped).toEqual([7]);
    expect(setup({ stopping: true }).host.querySelector('button')!.disabled).toBe(true);
  });

  it('shows text, mark and sources; only a card is a link', () => {
    const { host, text } = setup({
      state: 'done', endedAt: 3000, result: { spoken: 'SPOKEN', text: 'The answer.', sources: ['FIX-1', 'docs/a.md'], mark: 'derived' },
    });
    expect([text('-state'), text('-facts'), text('-text')]).toEqual(['Derived', 'sonnet 5.5, 2 seconds', 'The answer.']);
    expect([...host.querySelectorAll('a')].map(link => link.textContent)).toEqual(['FIX-1']);
    expect(text('-sources')).toContain('docs/a.md');
    expect(host.querySelector('button')).toBeNull();
  });

  it('says when nothing was found and when it failed', () => {
    const unknown = setup({ state: 'done', endedAt: 2000, result: { spoken: '', text: 'No trace of it.', sources: [], mark: 'unknown' } });
    expect([unknown.text('-state'), unknown.text('-sources')]).toEqual(['Not found out', 'No source']);
    expect(setup({ state: 'failed', endedAt: 2000, error: 'No checked result' }).host.querySelector('[role=alert]')!.textContent).toBe('No checked result');
  });
});
