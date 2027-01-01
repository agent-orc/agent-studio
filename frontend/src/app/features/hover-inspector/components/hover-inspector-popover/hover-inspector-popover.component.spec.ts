import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
import type { RunRecord } from '../../../../domain/tokens/run-timeline.model';
import type { HoverInspectorTarget } from '../../hover-inspector.model';
import { HoverInspectorPopoverComponent } from './hover-inspector-popover.component';

describe('HoverInspectorPopoverComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [HoverInspectorPopoverComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
  });

  async function render(target: HoverInspectorTarget): Promise<ComponentFixture<HoverInspectorPopoverComponent>> {
    const fixture = TestBed.createComponent(HoverInspectorPopoverComponent);
    fixture.componentRef.setInput('target', target);
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  }

  const text = (fixture: ComponentFixture<unknown>, id: string) =>
    (fixture.nativeElement as HTMLElement).querySelector(`[data-testid="${id}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;

  it('shows the fields a decision record has and leaves out the rest', async () => {
    const fixture = await render({ kind: 'decision', id: 'DEC-AGT-12' });
    expect(text(fixture, 'hover-inspector-loading')).toBe('Loading details');

    http.expectOne('/api/decision-records/DEC-AGT-12').flush({
      id: 'DEC-AGT-12', question: 'Keep the release hold?', status: 'decided',
      options: [{ id: 'keep', label: 'Keep it' }, { id: 'lift', label: 'Lift it' }], choice: 'keep',
      reasons: 'Shards still time out.', deciders: [{ kind: 'owner', identity: 'owner', verdict: 'keep', atUtc: '', shadow: false }],
      timeline: [],
    });
    fixture.detectChanges();
    await fixture.whenStable();
    expect(text(fixture, 'hover-inspector-decision-question')).toBe('Keep the release hold?');
    expect(text(fixture, 'hover-inspector-decision-chosen')).toBe('Chosen: Keep it');
    expect(text(fixture, 'hover-inspector-decision-rejected')).toBe('Rejected: Lift it');
    expect(text(fixture, 'hover-inspector-decision-reason')).toBe('Reason: Shards still time out.');
    expect(text(fixture, 'hover-inspector-decision-decider')).toBe('Deciderowner (Owner)');
    expect(text(fixture, 'hover-inspector-decision-second-opinion')).toBeNull();
    expect(text(fixture, 'hover-inspector-decision-versions')).toBeNull();

    http.expectOne('/api/decision-records/DEC-AGT-12/cost').flush({
      decisionId: 'DEC-AGT-12', ledgerAvailable: true,
      making: { total: { calls: 2, tokens: 3_000, listUsd: 0.02, missingUsage: 0, unpricedTokens: 0 }, byDecider: [] },
      waiting: { affectedCards: 0, totalMilliseconds: 0, cards: [] },
      consequences: { total: { calls: 0, tokens: 0, listUsd: null, missingUsage: 0, unpricedTokens: 0 }, items: [] },
    });
    fixture.detectChanges();
    await fixture.whenStable();
    expect(text(fixture, 'hover-inspector-decision-cost')).toBe('Cost3.0k tok · $0.02 · 2 calls');
    expect(text(fixture, 'hover-inspector-decision-impact')).toBeNull();
    expect((fixture.nativeElement as HTMLElement).getAttribute('aria-label')).toBe('Decision DEC-AGT-12');
  });

  it('says so when a decision record cannot be read', async () => {
    const fixture = await render({ kind: 'decision', id: 'DEC-AGT-404' });
    http.expectOne('/api/decision-records/DEC-AGT-404').flush(null, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    await fixture.whenStable();
    expect(text(fixture, 'hover-inspector-empty')).toBe('Decision DEC-AGT-404 could not be loaded.');
  });

  it('shows the card rollup at once and the token analysis when it answers', async () => {
    const fallback = {
      calls: 2, inputTokens: 1_000, outputTokens: 200, cacheReadTokens: 3_000, cacheCreationTokens: 0, totalTokens: 4_200,
      estimatedApiCostUsd: 0.12, lastModel: null, lastUpdate: null, entries: [],
    };
    const fixture = await render({ kind: 'card', project: 'Studio', jobId: 'job-1', label: 'AGT-1', taskType: 'bug', fallback });
    expect(text(fixture, 'hover-inspector-source')).toBe('Recorded calls of the card');
    expect(text(fixture, 'hover-inspector-total')).toBe('4.2k tok · $0.12');

    http.expectOne('/api/projects/Studio/token-usage/analysis/cards/job-1').flush({
      card: {
        project: 'Studio', jobId: 'job-1', key: 'AGT-1', title: 't', state: null, taskType: 'bug', tags: [], outcome: 'open',
        rounds: 1, inFlight: true, firstActivity: null, lastActivity: null, totalTokens: 5_000, costUsd: 0.2, costComplete: true,
        slices: [{ kind: 'coding', model: 'm', level: '', cli: '', host: '', day: '', input: 1_000, output: 1_000, cacheRead: 3_000, cacheWrite: 0, reasoning: null, costUsd: 0.2, priced: true, calls: 3 }],
      },
      events: [], freshness: { status: 'complete' }, disclaimer: '',
    });
    http.expectOne(request => request.url === '/api/workspace/tokens/analysis').flush({ cards: [] });
    fixture.detectChanges();
    await fixture.whenStable();
    expect(text(fixture, 'hover-inspector-source')).toBe('Token analysis of the card');
    expect(text(fixture, 'hover-inspector-total')).toBe('5.0k tok · $0.20');
    expect(text(fixture, 'hover-inspector-median')).toBeNull();
  });

  it('renders a run from its own rollup without a request', async () => {
    const run = {
      index: 3, durationSeconds: 90, startedAt: '2026-12-13T10:00:00Z',
      tokenSummary: { calls: 2, inputTokens: 1_000, outputTokens: 200, cacheReadTokens: 0, cacheCreationTokens: 0, totalTokens: 1_200, lastModel: null, lastUpdate: null, entries: [] },
    } as unknown as RunRecord;
    const fixture = await render({ kind: 'run', label: 'AGT-1 · Run #3', role: 'First run', run });
    http.expectNone(() => true);
    expect(text(fixture, 'hover-inspector-total')).toBe('1.2k tok');
    expect(text(fixture, 'hover-inspector-activity')).toBe('2 calls · 1m 30s');
    expect(text(fixture, 'hover-inspector-cache-share')).toBe('0% of prompt tokens read from cache');
  });
});
