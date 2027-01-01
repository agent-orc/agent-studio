import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { exampleCostAccount } from '../testing/goal-page.fixture';
import { GoalCostsComponent } from './goal-costs';

const COST_URL = '/api/workspaces/ws-goals/projects/PROJ-002/quota/goals/MEMO-G10';
const WORKSPACE = { id: 'ws-goals', projects: [{ id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'MEMO', workspaceId: 'ws-goals', archived: false }] } as unknown as RegistryWorkspaceListItem;

describe('GoalCostsComponent', () => {
  let controller: HttpTestingController | null = null;

  async function setup(address = 'PROJ-002', workspaces: RegistryWorkspaceListItem[] | null = [WORKSPACE]) {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()] });
    if (workspaces) TestBed.inject(ProjectLookupService).setWorkspaces(workspaces);
    const fixture = TestBed.createComponent(GoalCostsComponent);
    fixture.componentRef.setInput('projectId', address);
    fixture.componentRef.setInput('goalKey', 'MEMO-G10');
    await fixture.whenStable();
    controller = TestBed.inject(HttpTestingController);
    const host = fixture.nativeElement as HTMLElement;
    const text = (testId: string) => host.querySelector(`[data-testid="${testId}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
    return { fixture, http: controller, host, text };
  }

  afterEach(() => { controller?.verify(); controller = null; });

  it('shows "Cost account not available yet" and no figures on 404', async () => {
    const { fixture, http, text } = await setup();
    http.expectOne(COST_URL).flush({ error: 'not found' }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    expect(text('goal-costs-unavailable')).toBe('Cost account not available yet');
    expect(text('goal-costs-spent')).toBeNull();
    expect(text('goal-costs-budget')).toBeNull();
  });

  it('shows spent as a lower bound with the unpriced count and "No budget set" for budget and share', async () => {
    const { fixture, http, text } = await setup();
    http.expectOne(COST_URL).flush(exampleCostAccount());
    await fixture.whenStable();
    expect(text('goal-costs-spent')).toBe('At least 42.35 USD');
    expect(text('goal-costs-unpriced-count')).toBe('3');
    expect(text('goal-costs-unpriced')).toBe('Spend is at least this amount: 3 entries have no price.');
    expect(text('goal-costs-budget')).toBe('No budget set');
    expect(text('goal-costs-share')).toBe('No budget set');
    expect(text('goal-costs-unavailable')).toBeNull();
    expect(text('goal-costs-ledger')).toBeNull();
  });

  it('shows spent without the lower-bound note when every entry is priced, and a partial ledger', async () => {
    const { fixture, http, text } = await setup('memo');
    http.expectOne(COST_URL).flush(exampleCostAccount({ totalPricedUsd: 0, unpricedEntryCount: 0,
      freshness: { status: 'partial', warning: 'Ledger stage-2 could not be read.' } }));
    await fixture.whenStable();
    expect(text('goal-costs-spent')).toBe('0.00 USD');
    expect(text('goal-costs-unpriced')).toBeNull();
    expect(text('goal-costs-ledger')).toBe('Ledger stage-2 could not be read.');
  });

  it('treats an answer without a priced total as a failure, never as zero', async () => {
    const { fixture, http, text } = await setup('Demo Project');
    http.expectOne(COST_URL).flush({ goalKey: 'MEMO-G10' });
    await fixture.whenStable();
    expect(text('goal-costs-spent')).toBeNull();
    expect(text('goal-costs-error')).toContain('The cost account could not be read.');
  });

  it('names the Owner on 403 and offers a retry on other failures', async () => {
    const forbidden = await setup();
    forbidden.http.expectOne(COST_URL).flush({}, { status: 403, statusText: 'Forbidden' });
    await forbidden.fixture.whenStable();
    expect(forbidden.text('goal-costs-forbidden')).toBe('Only the Owner reads the cost account.');
    TestBed.resetTestingModule();

    const failed = await setup();
    failed.http.expectOne(COST_URL).flush({}, { status: 500, statusText: 'Server Error' });
    await failed.fixture.whenStable();
    failed.host.querySelector<HTMLButtonElement>('[data-testid="goal-costs-error"] button')!.click();
    failed.http.expectOne(COST_URL).flush(exampleCostAccount({ unpricedEntryCount: 1 }));
    await failed.fixture.whenStable();
    expect(failed.text('goal-costs-unpriced')).toBe('Spend is at least this amount: 1 entry has no price.');
  });

  it('waits for the registry, then reads the cost account of the named project', async () => {
    const { fixture, http, text } = await setup('PROJ-002', null);
    expect(text('goal-costs-loading')).toBe('Reading the cost account…');
    http.expectNone(() => true);
    TestBed.inject(ProjectLookupService).setWorkspaces([WORKSPACE]);
    await fixture.whenStable();
    http.expectOne(COST_URL).flush(exampleCostAccount());
    await fixture.whenStable();
    expect(text('goal-costs-spent')).toContain('42.35');
  });

  it('does not read again when the registry refreshes with the same project', async () => {
    const { fixture, http } = await setup();
    http.expectOne(COST_URL).flush(exampleCostAccount());
    TestBed.inject(ProjectLookupService).setWorkspaces([{ ...WORKSPACE, projects: [...WORKSPACE.projects.map(project => ({ ...project }))] }]);
    await fixture.whenStable();
    http.expectNone(COST_URL);
  });

  it('names a project the registry does not know', async () => {
    const { text } = await setup('NOPE');
    expect(text('goal-costs-unknown-project')).toContain('NOPE');
  });
});
