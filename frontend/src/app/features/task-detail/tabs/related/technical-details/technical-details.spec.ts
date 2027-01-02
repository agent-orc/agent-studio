import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TaskInfo } from '../../../../../models/task.model';
import { TechnicalDetailsComponent } from './technical-details';
import { technicalFacts } from './technical-details.model';

const card = {
  id: 'a', kind: 'task', taskType: 'feature', mode: 'coding', createdAt: '2026-12-28T04:33:00', folderPath: '/cards/a',
  gitContext: { branch: 'task/a' }, integration: { status: 'integrated', integrationBranch: 'develop', sha: 'abc1234' },
  commits: [{ sha: '1'.repeat(40), shortSha: '1111111', supersededByAttempt: 'run-2' }, { sha: '2'.repeat(40), shortSha: '2222222' }],
} as unknown as TaskInfo;
const next = { model: 'claude-opus-5-6', cliType: 'claude' as const, thinkingLevel: 'high' };
const values = (info: TaskInfo) => Object.fromEntries(technicalFacts(info, next, null).map(fact => [fact.label, fact.value]));

afterEach(() => vi.unstubAllGlobals());

describe('TechnicalDetailsComponent', () => {
  it('names the run settings and where the work is', () => {
    expect(values(card)).toEqual({
      'Card type': 'feature, coding', 'Model for the next attempt': 'claude-opus-5-6', 'Runs with': expect.stringMatching(/, high$/),
      Branch: 'task/a', Delivery: '2'.repeat(40), 'On develop as': 'abc1234', Commits: '2222222', Created: '28 Dec, 04:33',
      Log: '/cards/a/logs/cli-output.log',
    });
  });

  it('has no value where no record holds one', () => {
    const facts = values({ ...card, commits: [], gitContext: null, integration: { status: 'pending', sha: 'abc1234' } } as unknown as TaskInfo);
    for (const label of ['Branch', 'Delivery', 'On develop as', 'Commits']) expect(facts[label]).toBeNull();
  });

  it('takes branch and creation time from the record while the card itself has none', () => {
    const facts = technicalFacts({ ...card, createdAt: '', gitContext: null, integration: null } as unknown as TaskInfo, next,
      { integrationBranch: 'next', branch: 'task/b', createdAt: '2026-12-27T16:00:00' });
    expect(facts.find(fact => fact.id === 'branch')?.value).toBe('task/b');
    expect(facts.find(fact => fact.id === 'created')?.value).toBe('27 Dec, 16:00');
    expect(facts.find(fact => fact.id === 'merged')?.label).toBe('On next as');
  });

  it('copies a value and says so', async () => {
    const writeText = vi.fn(() => Promise.resolve());
    vi.stubGlobal('navigator', { clipboard: { writeText } });
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(TechnicalDetailsComponent);
    fixture.componentRef.setInput('info', card);
    fixture.componentRef.setInput('next', next);
    await fixture.whenStable();
    const row = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="technical-branch"]')!;
    row.querySelector('button')!.click();
    await vi.waitFor(() => expect(row.querySelector('button')!.getAttribute('aria-label')).toBe('Copied Branch'));
    expect(writeText).toHaveBeenCalledWith('task/a');
    fixture.destroy();
  });
});
