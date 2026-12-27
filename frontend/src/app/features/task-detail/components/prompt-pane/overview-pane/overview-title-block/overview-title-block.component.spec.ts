import { afterEach, describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { OverviewTitleBlockComponent } from './overview-title-block.component';
import type { TaskInfo } from '../../../../../../models/task.model';

/**
 * AGT-2819 split the Overview pane's hero block out of
 * `overview-pane.component.ts`. These cases were the pane's own title and
 * promote coverage and are asserted here unchanged, so the split is proven not
 * to alter public behaviour.
 */
function baseJob(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id: 'test-1', taskKey: 'wp::test-1', key: 'wp::test-1', title: 'Test', state: '2-ready',
    order: 1, agent: 'human', createdAt: new Date().toISOString(),
    watchPath: '/tmp', projectName: 'test', folderPath: '/tmp/test-1',
    lastActivity: new Date().toISOString(), sessionName: null,
    model: null, cliType: null, useOwnSession: null, lastUsage: null,
    execution: null, commit: null,
    ...overrides,
  };
}

async function build(job: TaskInfo) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [OverviewTitleBlockComponent],
    providers: [
      provideZonelessChangeDetection(),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  }).compileComponents();
  const fixture = TestBed.createComponent(OverviewTitleBlockComponent);
  fixture.componentRef.setInput('job', job);
  fixture.detectChanges();
  return fixture;
}

afterEach(() => {
  TestBed.resetTestingModule();
});

describe('OverviewTitleBlockComponent', () => {
  it.each([null, 'A **plain-text** summary.'])('starts with both reading levels closed (%s)', async summary => {
    const fixture = await build(baseJob({ summary }));
    fixture.componentRef.setInput('promptMarkdown', '## Run the focused checks');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const disclosure = host.querySelector<HTMLButtonElement>('[data-testid="overview-agent-brief"]')!;
    expect(disclosure.getAttribute('aria-expanded')).toBe('false');
    const toggle = host.querySelector<HTMLButtonElement>('[data-testid="overview-summary-toggle"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(host.querySelector('[data-testid="overview-summary"]')).toBeNull();
    toggle.click();
    fixture.detectChanges();
    const summaryNode = host.querySelector('[data-testid="overview-summary"]');
    expect(summaryNode?.textContent ?? null).toBe(summary);
    if (summaryNode) {
      expect(summaryNode.children.length).toBe(0);
      expect(summaryNode.compareDocumentPosition(disclosure) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    }
    disclosure.click();
    fixture.detectChanges();
    expect(disclosure.getAttribute('aria-expanded')).toBe('true');
    expect(!!host.querySelector('[data-testid="overview-agent-brief-body"]')).toBe(true);
  });

  it('keeps independent disclosures across a refresh and resets them for the next card', async () => {
    const fixture = await build(baseJob({ summary: 'Plan for the first card.' }));
    fixture.componentRef.setInput('promptMarkdown', 'Full instructions.');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const toggle = host.querySelector<HTMLButtonElement>('[data-testid="overview-summary-toggle"]')!;
    const brief = host.querySelector<HTMLButtonElement>('[data-testid="overview-agent-brief"]')!;
    toggle.click();
    brief.click();
    fixture.componentRef.setInput('job', baseJob({ summary: 'Updated plan.' }));
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="overview-summary"]')?.textContent).toBe('Updated plan.');
    expect(brief.getAttribute('aria-expanded')).toBe('true');
    toggle.click();
    fixture.detectChanges();
    expect(brief.getAttribute('aria-expanded')).toBe('true');
    expect(host.querySelector('[data-testid="overview-summary"]')).toBeNull();
    toggle.click();
    fixture.componentRef.setInput('job', baseJob({ taskKey: 'wp::next', summary: 'Next plan.' }));
    fixture.detectChanges();
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(brief.getAttribute('aria-expanded')).toBe('false');
    expect(host.querySelector('[data-testid="overview-agent-brief-body"]')).toBeNull();
  });

  it('keeps the server waiting reason visible in the loaded Overview title', async () => {
    const fixture = await build(baseJob({ waitingReason: 'waits for a free slot' }));
    expect(fixture.nativeElement.querySelector('[data-testid="card-waiting-reason"]')?.textContent)
      .toContain('waits for a free slot');
  });

  it('shows transitive held-card links in the loaded Overview title', async () => {
    const fixture = await build(baseJob({
      state: '5e-escalated', transitiveWaiters: { count: 2, keys: ['AGT-1', 'AGT-2'] },
    }));
    const held = fixture.nativeElement.querySelector('[data-testid="detail-held-cards"]');
    expect(held?.textContent).toContain('holds 2 cards:');
    expect([...held.querySelectorAll('a')].map((link: unknown) => (link as HTMLAnchorElement).textContent?.trim()))
      .toEqual(['AGT-1', 'AGT-2']);
  });

  it('compiles + instantiates without throwing', async () => {
    const fixture = await build(baseJob());
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('leaves the key, title and project to the task header (AGT-5021)', async () => {
    const host = (await build(baseJob({ title: 'A title' }))).nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="overview-title"]')).toBeNull();
    expect(host.querySelector('[data-testid="overview-title-key"]')).toBeNull();
    expect(host.querySelector('[data-testid="overview-title-project"]')).toBeNull();
    expect(host.querySelector('[data-testid="overview-title-lane"]')).not.toBeNull();
  });

  it('shows orchestrator creation provenance in the visible task heading', async () => {
    const fixture = await build(baseJob({ creationSource: 'orchestrator', createdBy: 'Orchestrator' }));
    const provenance = fixture.nativeElement.querySelector(
      '[data-testid="overview-created-by-orchestrator"]',
    ) as HTMLElement | null;

    expect(provenance?.textContent).toContain('Created by Orchestrator');
  });

  it('renders the lifecycle phase chip with elapsed time from the injected tick', async () => {
    // A fixed tick: with the real clock a slow TestBed compile moves the
    // elapsed wording past 0:42 on a loaded host.
    const nowMs = Date.parse('2026-07-11T00:00:42Z');
    const fixture = await build(baseJob({
      state: '3-progress',
      phase: 'loop-waiting',
      phaseEnteredAt: '2026-07-11T00:00:00Z',
    }));
    fixture.componentRef.setInput('nowMs', nowMs);
    fixture.detectChanges();
    await fixture.whenStable();

    const phase = (fixture.nativeElement as HTMLElement)
      .querySelector('[data-testid="overview-title-phase"]');
    expect(phase?.textContent).toContain('Waiting for loop continuation 0:42');
    expect(phase?.getAttribute('data-tone')).toBe('info');
  });

  it('promote affordance: shown only on a finished planning task across its finished lanes', async () => {
    const fixture = await build(baseJob({ mode: 'planning', state: '4-auto-review' }));
    const c = fixture.componentInstance;
    expect(c.canPromote()).toBe(true);
    for (const state of ['5-human-review', '6-completed']) {
      fixture.componentRef.setInput('job', baseJob({ mode: 'planning', state }));
      try { fixture.detectChanges(); } catch { /* ignore */ }
      expect(c.canPromote()).toBe(true);
    }
  });

  it('promote affordance: hidden on a planning task that has not finished', async () => {
    const fixture = await build(baseJob({ mode: 'planning', state: '1-preparation' }));
    const c = fixture.componentInstance;
    expect(c.canPromote()).toBe(false);
    for (const state of ['2-ready', '3-progress', '1b-needs-human-review']) {
      fixture.componentRef.setInput('job', baseJob({ mode: 'planning', state }));
      try { fixture.detectChanges(); } catch { /* ignore */ }
      expect(c.canPromote()).toBe(false);
    }
  });

  it('promote affordance: hidden on research tasks even when finished (research is read-only)', async () => {
    const fixture = await build(baseJob({ mode: 'research', state: '6-completed' }));
    expect(fixture.componentInstance.canPromote()).toBe(false);
  });

  it('promote affordance: hidden on coding tasks and on legacy payloads with no mode', async () => {
    const fixture = await build(baseJob({ mode: 'coding', state: '6-completed' }));
    const c = fixture.componentInstance;
    expect(c.canPromote()).toBe(false);

    // Legacy payloads omit `mode`; the affordance must stay hidden (read as coding).
    fixture.componentRef.setInput('job', baseJob({ state: '6-completed' }));
    try { fixture.detectChanges(); } catch { /* ignore */ }
    expect(c.canPromote()).toBe(false);
  });

  it('promote affordance: the promote button is in the DOM for a finished planning task, absent for research', async () => {
    const fixture = await build(baseJob({ mode: 'planning', state: '5-human-review' }));
    expect(
      fixture.nativeElement.querySelector('[data-testid="overview-promote-btn"]'),
    ).not.toBeNull();

    fixture.componentRef.setInput('job', baseJob({ mode: 'research', state: '5-human-review' }));
    try { fixture.detectChanges(); } catch { /* ignore */ }
    expect(
      fixture.nativeElement.querySelector('[data-testid="overview-promote-btn"]'),
    ).toBeNull();
  });

  it('promote affordance: the compact spawn-panel action delegates to the existing promote flow', async () => {
    const fixture = await build(baseJob({
      mode: 'planning',
      state: '5-human-review',
      planningSpawn: {
        spawned: [],
        spawnedCount: 0,
        noFollowUpDeclared: false,
        contractSatisfied: false,
      },
    }));
    const promote = vi.spyOn(fixture.componentInstance, 'promote').mockImplementation(() => undefined);

    (fixture.nativeElement.querySelector('[data-testid="overview-promote-btn"]') as HTMLButtonElement).click();

    expect(promote).toHaveBeenCalledOnce();
  });

  it('keeps the hero block on the reusable left-aligned prose measure', async () => {
    const fixture = await build(baseJob());
    const title = (fixture.nativeElement as HTMLElement)
      .querySelector('[data-testid="overview-title-block"]');

    expect(title?.classList.contains('studio-measure')).toBe(true);
    expect(title?.classList.contains('studio-measure--prose')).toBe(true);
  });

  it('offers Create implementation cards on a reviewed concept card with a linked Dossier only', async () => {
    const dossier = { noDossierNeeded: false, contractSatisfied: true,
      repoRelativePath: 'docs/delivery-flow/index.html' };
    const reviewed = await build(baseJob({ mode: 'concept', state: '5-human-review', conceptDossier: dossier }));
    expect(reviewed.nativeElement.querySelector('[data-testid="concept-promotion-open"]')?.textContent)
      .toContain('Create implementation cards');

    const running = await build(baseJob({ mode: 'concept', state: '3-progress', conceptDossier: dossier }));
    expect(running.nativeElement.querySelector('[data-testid="concept-promotion"]')).toBeNull();

    const unlinked = await build(baseJob({ mode: 'concept', state: '6-completed',
      conceptDossier: { noDossierNeeded: true, contractSatisfied: true } }));
    expect(unlinked.nativeElement.querySelector('[data-testid="concept-promotion"]')).toBeNull();
  });
});
