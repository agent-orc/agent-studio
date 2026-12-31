import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';

import { WorkspaceQuotaComponent, workspaceQuotaState } from './workspace-quota.component';

const usage = (modelTokens: number) => ({ modelTokens, modelCostUsd: 0, computeCoreHours: 0, hostingSlots: 0 });
// fixed-date: quota week fixture (Monday 12 Oct 2026 UTC), not a clock read
const WEEK_START = '2026-10-12T00:00:00Z';

function snapshot(overrides: Record<string, unknown> = {}) {
  return {
    workspaceId: 'ws-a', projectId: null, weekStartUtc: WEEK_START, weekEndUtc: '2026-10-19T00:00:00Z',
    limits: { modelTokensPerWeek: 100, computeCoreHoursPerWeek: null, hostingSlots: null },
    usage: usage(40), remaining: usage(60), status: 'ok', biggestConsumers: [], biggestProjects: [],
    dailyTrend: Array.from({ length: 7 }, (_, index) => usage(index * 10)),
    meterComplete: true, overrideActive: false, codingAllowed: true, hostingAllowed: true, message: null,
    ...overrides,
  };
}

describe('WorkspaceQuotaComponent', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [WorkspaceQuotaComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  async function render(workspaceId = 'ws-a', projectId: string | null = null) {
    const fixture = TestBed.createComponent(WorkspaceQuotaComponent);
    fixture.componentRef.setInput('workspaceId', workspaceId);
    fixture.componentRef.setInput('projectId', projectId);
    await fixture.whenStable();
    return { fixture, component: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
  }
  const text = (root: HTMLElement, testId: string) => root.querySelector(`[data-testid="${testId}"]`)?.textContent?.trim() ?? null;

  it('saves weekly USD and explicit cache policy for a project', async () => {
    const { fixture, component } = await render('ws-a', 'project-a');
    http.expectOne('/api/workspaces/ws-a/projects/project-a/quota').flush(snapshot());
    await fixture.whenStable();
    component.update('weeklyBudgetUsd', 25);
    component.setCacheReads(false);
    component.save();
    const request = http.expectOne('/api/workspaces/ws-a/projects/project-a/quota');
    expect(request.request.body.weeklyBudgetUsd).toBe(25);
    expect(request.request.body.includeCacheReads).toBe(false);
    request.flush(null);
    http.expectOne('/api/workspaces/ws-a/projects/project-a/quota').flush(snapshot());
  });

  it('keeps a saved card budget when an earlier load finishes after the save', async () => {
    const { component } = await render('ws-a', 'project-a');
    const url = '/api/workspaces/ws-a/projects/project-a/quota';
    http.expectOne(url).flush(snapshot());
    component.cardId.set('BUD-1');
    component.loadCardBudget();
    const pending = http.expectOne(url + '/cards/BUD-1');
    component.cardUsd.set(25);
    component.saveCardBudget();
    const save = http.expectOne(url + '/cards/BUD-1');
    expect(save.request.body.usd).toBe(25);
    save.flush(null);
    pending.flush({ usd: 5, uncachedTokens: 100 });
    expect([component.cardUsd(), component.cardTokens()]).toEqual([25, null]);
  });

  it('keeps the new project draft when the previous project save succeeds late', async () => {
    const { fixture, component } = await render('ws-a', 'alpha');
    const alpha = '/api/workspaces/ws-a/projects/alpha/quota';
    const beta = '/api/workspaces/ws-a/projects/beta/quota';
    http.expectOne(alpha).flush(snapshot({ projectId: 'alpha' }));
    component.save();
    const saving = http.expectOne(alpha);
    fixture.componentRef.setInput('projectId', 'beta');
    await fixture.whenStable();
    http.expectOne(beta).flush(snapshot({ projectId: 'beta' }));
    component.update('weeklyBudgetUsd', 70);
    saving.flush(null);
    expect(component.saving()).toBe(false);
    http.expectNone(beta);
    expect(component.limits().weeklyBudgetUsd).toBe(70);
  });

  it('keeps a pending save and its error in the project that started it', async () => {
    const { fixture, component } = await render('ws-a', 'alpha');
    const alpha = '/api/workspaces/ws-a/projects/alpha/quota';
    const beta = '/api/workspaces/ws-a/projects/beta/quota';
    http.expectOne(alpha).flush(snapshot({ projectId: 'alpha' }));
    component.save();
    const first = http.expectOne(alpha);
    fixture.componentRef.setInput('projectId', 'beta');
    await fixture.whenStable();
    http.expectOne(beta).flush(snapshot({ projectId: 'beta' }));
    component.save();
    const second = http.expectOne(beta);
    first.flush(null, { status: 403, statusText: 'Forbidden' });
    expect(component.saving()).toBe(true);
    expect(component.error()).toBeNull();
    second.flush(null, { status: 403, statusText: 'Forbidden' });
    expect(component.saving()).toBe(false);
    expect(component.error()).toContain('Could not save quota');
    component.save();
    http.expectOne(beta).flush(null);
    http.expectOne(beta).flush(snapshot({ projectId: 'beta' }));
    expect(component.error()).toBeNull();
  });

  it('sets a lifetime card budget with uncached tokens', async () => {
    const { fixture, component } = await render('ws-a', 'project-a');
    http.expectOne('/api/workspaces/ws-a/projects/project-a/quota').flush(snapshot());
    await fixture.whenStable();
    component.cardId.set('BUD-1');
    component.cardTokens.set(500);
    component.saveCardBudget();
    const request = http.expectOne('/api/workspaces/ws-a/projects/project-a/quota/cards/BUD-1');
    expect(request.request.body).toEqual({ usd: null, uncachedTokens: 500 });
    request.flush(null);
  });

  it('marks the priced subtotal and links to unpriced model details', async () => {
    const { fixture, root } = await render();
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot({ usage: { ...usage(40), modelCostUsd: 3.5, unpricedRuns: 2 } }));
    await fixture.whenStable();
    expect(text(root, 'workspace-quota-cost')).toContain('priced subtotal');
    expect(text(root, 'workspace-quota-cost')).toContain('2 runs without price');
    expect(root.querySelector('[data-testid="workspace-quota-cost"] a')?.getAttribute('href')).toBe('#/workspace/settings/tokens');
  });

  it('dates every trend row from the UTC week start', async () => {
    const { fixture, root } = await render();
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot());
    await fixture.whenStable();

    const rows = Array.from(root.querySelectorAll('.workspace-quota__trend > span'));
    expect(rows).toHaveLength(7);
    expect(rows[0].textContent).toContain('Mon 12 Oct');
    expect(rows[0].querySelector('time')?.getAttribute('datetime')).toBe('2026-10-12');
    expect(rows[6].textContent).toContain('Sun 18 Oct');
    expect(rows[6].textContent).toContain('60 tokens');
    expect(text(root, 'workspace-quota-week-period'))
      .toContain('Admission week: 12 Oct 2026, 00:00 UTC to 19 Oct 2026, 00:00 UTC.');
    expect(root.textContent).not.toContain('Day 1');
  });

  it('ignores an answer superseded by a later refresh', async () => {
    const { fixture, component, root } = await render();
    const first = http.expectOne('/api/workspaces/ws-a/quota');
    component.refresh();
    const second = http.expectOne('/api/workspaces/ws-a/quota');

    second.flush(snapshot({ status: 'warning', message: 'Workspace A used 85 % of its weekly model tokens.' }));
    first.flush(snapshot({ status: 'blocked', message: 'Weekly quota reached.' }));
    await fixture.whenStable();

    expect(component.snapshot()?.status).toBe('warning');
    expect(text(root, 'workspace-quota-state')).toBe('Warning');
    expect((root.querySelector('[data-testid="workspace-quota-state"]') as HTMLElement).dataset['tone']).toBe('warning');
  });

  it('ignores the previous scope once the project input changes', async () => {
    const { fixture, component } = await render('ws-a', 'p-alpha');
    const alpha = http.expectOne('/api/workspaces/ws-a/projects/p-alpha/quota');

    fixture.componentRef.setInput('projectId', 'p-beta');
    alpha.flush(snapshot({ projectId: 'p-alpha', status: 'blocked' }));
    expect(component.snapshot()).toBeNull();

    await fixture.whenStable();
    http.expectOne('/api/workspaces/ws-a/projects/p-beta/quota').flush(snapshot({ projectId: 'p-beta' }));
    expect(component.snapshot()?.projectId).toBe('p-beta');
  });

  it('drops the previous workspace snapshot at once when the workspace input changes', async () => {
    const { fixture, component } = await render('ws-a');
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot({ status: 'blocked' }));
    await fixture.whenStable();
    expect(component.snapshot()?.workspaceId).toBe('ws-a');

    fixture.componentRef.setInput('workspaceId', 'ws-b');
    await fixture.whenStable();
    expect(component.snapshot()).toBeNull();
    http.expectOne('/api/workspaces/ws-b/quota').flush(snapshot({ workspaceId: 'ws-b' }));
    expect(component.snapshot()?.workspaceId).toBe('ws-b');
  });

  it('hides the meter line without a limit and shows it when a limit waits for the meter', async () => {
    const { fixture, component, root } = await render();
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot({ limits: null, meterComplete: false }));
    await fixture.whenStable();
    expect(text(root, 'workspace-quota-meter')).toBeNull();
    expect(text(root, 'workspace-quota-state')).toBe('No limit');

    component.refresh();
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot({ meterComplete: false }));
    await fixture.whenStable();
    expect(text(root, 'workspace-quota-meter')).toContain('Admission waits for the meter');
  });

  it('labels full hosting slots and shows their message', async () => {
    const message = 'All 2 hosting slots are in use; new deploys wait until an environment stops.';
    const { fixture, root } = await render();
    http.expectOne('/api/workspaces/ws-a/quota').flush(snapshot({
      status: 'hosting-full', message, hostingAllowed: false,
      limits: { modelTokensPerWeek: null, computeCoreHoursPerWeek: null, hostingSlots: 2 },
    }));
    await fixture.whenStable();

    expect(root.querySelector('[data-testid="workspace-quota"]')?.getAttribute('data-status')).toBe('hosting-full');
    expect(text(root, 'workspace-quota-state')).toBe('Hosting slots full');
    expect(root.textContent).toContain(message);
  });
});

describe('workspaceQuotaState', () => {
  const limits = { modelTokensPerWeek: 10, computeCoreHoursPerWeek: null, hostingSlots: null };
  it('maps quota states to tones', () => {
    expect(workspaceQuotaState({ status: 'ok', limits, overrideActive: false })).toEqual({ tone: 'success', label: 'Within quota' });
    expect(workspaceQuotaState({ status: 'ok', limits: null, overrideActive: false })).toEqual({ tone: 'neutral', label: 'No limit' });
    expect(workspaceQuotaState({ status: 'warning', limits, overrideActive: false }).tone).toBe('warning');
    expect(workspaceQuotaState({ status: 'hosting-full', limits, overrideActive: false }).tone).toBe('warning');
    expect(workspaceQuotaState({ status: 'blocked', limits, overrideActive: false }).tone).toBe('danger');
    expect(workspaceQuotaState({ status: 'blocked', limits, overrideActive: true })).toEqual({ tone: 'info', label: 'Owner override active' });
  });
});
