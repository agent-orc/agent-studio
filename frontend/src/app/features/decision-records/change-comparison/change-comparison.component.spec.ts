import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { ChangeComparison, ComparisonPlan } from '../decision-record';
import { ChangeComparisonComponent } from './change-comparison.component';

const url = '/api/decision-records/DEC-INST-20/comparison';

const plan: ComparisonPlan = {
  decisionId: 'DEC-INST-20', objectKind: 'prompt', objectId: 'hiring-shadow.md', beforeVersion: 'v1', afterVersion: 'v2',
  available: true, reason: null, limit: 5, maxLimit: 20, estimatedUsd: 0.1234, priced: true,
  cases: [
    { run: 'team-member:ws:k1', kind: 'team-member', atUtc: '2026-12-10T08:00:00Z', cli: 'claude', model: 'claude-sonnet-4-5',
      thinkingLevel: 'medium', estimatedUsd: 0.0617, priced: true },
    { run: 'team-member:ws:k2', kind: 'team-member', atUtc: '2026-12-09T08:00:00Z', cli: 'claude', model: 'claude-sonnet-4-5',
      thinkingLevel: 'medium', estimatedUsd: 0.0617, priced: true },
  ],
};

const result: ChangeComparison = {
  decisionId: 'DEC-INST-20', objectKind: 'prompt', objectId: 'hiring-shadow.md', beforeVersion: 'v1', afterVersion: 'v2',
  state: 'completed', summary: 'new-worse', limit: 5, startedBy: 'human:owner', startedAtUtc: '2026-12-14T10:00:00Z',
  finishedAtUtc: '2026-12-14T10:04:00Z', estimatedUsd: 0.1234, actualUsd: 0.0988,
  cases: [
    { run: 'team-member:ws:k1', kind: 'team-member', atUtc: '2026-12-10T08:00:00Z', model: 'claude-sonnet-4-5', thinkingLevel: 'medium',
      scoring: 'judge', old: { score: 4, verdict: 'better', note: 'Cites its sources.', costUsd: 0.02 },
      new: { score: 2, verdict: 'worse', note: 'Cites none of the grounds.', costUsd: 0.02 }, costUsd: 0.05 },
    { run: 'team-member:ws:k2', kind: 'team-member', atUtc: '2026-12-09T08:00:00Z', model: 'claude-sonnet-4-5', thinkingLevel: 'medium',
      scoring: 'judge', old: { score: null, verdict: null, note: null, costUsd: 0.02 },
      new: { score: null, verdict: null, note: null, costUsd: 0.02 }, costUsd: 0.0488, error: 'The judge returned no scores.' },
  ],
};

describe('ChangeComparisonComponent', () => {
  function setup(canStart: boolean) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(ChangeComparisonComponent);
    fixture.componentRef.setInput('recordId', 'DEC-INST-20');
    fixture.componentRef.setInput('canStart', canStart);
    fixture.detectChanges();
    return { fixture, http: TestBed.inject(HttpTestingController), host: fixture.nativeElement as HTMLElement };
  }

  it('shows the cases, model and cost estimate first and starts only with the estimate shown', async () => {
    const { fixture, http, host } = setup(true);
    http.expectOne({ method: 'GET', url }).flush({ plan, result: null });
    await fixture.whenStable();

    expect(host.querySelector('[data-testid="change-comparison-estimate"]')?.textContent).toContain('0.1234');
    expect(host.querySelectorAll('[data-testid="change-comparison-candidate"]')).toHaveLength(2);
    expect(host.textContent).toContain('claude-sonnet-4-5 · medium');
    const start = host.querySelector<HTMLButtonElement>('[data-testid="change-comparison-start"]')!;
    expect(start.classList).toContain('btn--primary');
    start.click();
    const request = http.expectOne({ method: 'POST', url });
    expect(request.request.body).toEqual({ cases: 5, estimatedUsd: 0.1234 });
    request.flush({ ...result, state: 'running', summary: null, cases: [], actualUsd: 0, finishedAtUtc: null });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="change-comparison-summary"]')?.textContent).toContain('Running');
    expect(host.querySelector('[data-testid="change-comparison-start"]')).toBeNull();
    http.verify();
  });

  it('reads the plan again for another number of cases', async () => {
    const { fixture, http, host } = setup(true);
    http.expectOne({ method: 'GET', url }).flush({ plan, result: null });
    await fixture.whenStable();
    const input = host.querySelector<HTMLInputElement>('[data-testid="change-comparison-cases"]')!;
    input.value = '12';
    input.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    http.expectOne({ method: 'GET', url: url + '?cases=12' }).flush({ plan: { ...plan, limit: 12 }, result: null });
    await fixture.whenStable();
    http.verify();
  });

  it('lists the verdict of the old and the new version per case with the summary and actual cost', async () => {
    const { fixture, http, host } = setup(false);
    http.expectOne({ method: 'GET', url }).flush({ plan, result });
    await fixture.whenStable();

    expect(host.querySelector('[data-testid="change-comparison-summary"]')?.textContent).toContain('New version worse');
    expect(host.querySelector('[data-testid="change-comparison-actual"]')?.textContent).toContain('0.0988');
    const rows = [...host.querySelectorAll('[data-testid="change-comparison-case"]')];
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('4 of 5');
    expect(rows[0].textContent).toContain('2 of 5');
    expect(rows[0].textContent).toContain('Worse');
    expect(rows[0].textContent).toContain('Cites none of the grounds.');
    expect(rows[1].textContent).toContain('The judge returned no scores.');
    expect(host.textContent).toContain('Only the Owner can start a comparison.');
    http.verify();
  });

  it('keeps the coding sample fixed and shows the release decision above individual cases', async () => {
    const { fixture, http, host } = setup(true);
    const line = { criterion: 'completeness', cases: 19, wins: 3, losses: 6, ties: 10, failed: 1, missing: 0,
      winShare: 3 / 19, lower95: 0.055, upper95: 0.376, beforeVersion: 'v1', afterVersion: 'v2', judgeModels: ['codex'] };
    http.expectOne(url).flush({ plan: { ...plan, objectKind: 'skill', limit: 20 },
      result: { ...result, objectKind: 'skill', limit: 20,
        report: { matched: 19, insufficient: true, passes: false, criteria: [line] } } });
    await fixture.whenStable();
    expect(host.querySelector('input')).toBeNull();
    expect(host.textContent).toContain('Insufficient evidence');
    expect(host.textContent).toContain('19 of 20 pairs matched');
    const row = host.querySelector('[data-testid="skill-criterion"]')!.textContent;
    expect(row).toContain('3 wins · 6 losses · 10 ties');
    expect(row).toContain('19 matched · 1 failed · 0 missing');
    expect(row).toContain('95% interval');
    expect(row).toContain('v1 to');
    expect(row).toContain('v2');
    expect(row).toContain('Judge codex');
    http.verify();
  });

  it('counts available coding inputs and preserves run rows when the estimate changes', async () => {
    const { fixture, http, host } = setup(true);
    const cases = Array.from({ length: 20 }, (_, i) => ({ ...plan.cases[0], kind: 'coding', run: 'coding:alpha:T-' + i + ':run',
      replayable: i !== 0, estimatedUsd: i === 0 ? 0 : 0.06 }));
    const skill = { ...plan, objectKind: 'skill', limit: 20, cases, estimatedUsd: 1.14 };
    http.expectOne(url).flush({ plan: skill });
    await fixture.whenStable();
    const row = () => host.querySelectorAll('[data-testid="change-comparison-candidate"]');
    const original = row()[0];
    expect(host.textContent).toContain('19 of 20 ready to replay');
    expect(host.textContent).toContain('Insufficient for release');
    expect(original.textContent).toContain('Inputs missing');
    const button = host.querySelector<HTMLButtonElement>('[data-testid="change-comparison-start"]')!;
    button.click();
    const start = http.expectOne({ method: 'POST', url });
    expect(start.request.body).toEqual({ cases: 20, estimatedUsd: 1.14 });
    start.flush({ message: 'Estimate changed.', plan: { ...skill, cases: [...cases].reverse(), estimatedUsd: 1.25 } },
      { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(row()[19]).toBe(original);
    expect(host.textContent).toContain('Estimate changed.');
    button.click();
    const retry = http.expectOne({ method: 'POST', url });
    expect(retry.request.body).toEqual({ cases: 20, estimatedUsd: 1.25 });
    retry.flush({ ...result, state: 'running', cases: [] });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="change-comparison-start"]')).toBeNull();
    http.verify();
  });

  it('says why no comparison is possible', async () => {
    const { fixture, http, host } = setup(true);
    http.expectOne({ method: 'GET', url }).flush({ plan: { ...plan, available: false, cases: [], estimatedUsd: 0,
      reason: 'This prompt is used only by coding runs, which keep no stored inputs.' }, result: null });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="change-comparison-unavailable"]')?.textContent)
      .toContain('This prompt is used only by coding runs, which keep no stored inputs.');
    expect(host.querySelector('[data-testid="change-comparison-start"]')).toBeNull();
    http.verify();
  });
});
