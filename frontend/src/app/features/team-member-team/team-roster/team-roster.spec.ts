import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { TeamRosterComponent } from './team-roster';

const profile = { memberSinceUtc: '2026-12-27T10:00:00Z', decisions: { count: 0, accepted: 0, overridden: 0, acceptancePercent: null },
  models: [], lastContext: null, costs: { lastSessionUsd: null, thisWeekPricedUsd: 0, thisWeekUnknownPriceSessions: 0 } };

describe('TeamRosterComponent', () => {
  it.each([
    ['the planned model before the first run', { plannedModel: { model: 'Model A', thinkingLevel: 'high' } }, 'Model A planned'],
    ['the last used model after a run', { plannedModel: null,
      models: [{ model: 'Model B', thinkingLevel: null, fromUtc: '2026-12-27T10:00:00Z', toUtc: null, decisions: 0 }] }, 'Model B'],
    ['no model line without a known route', { plannedModel: null }, null],
  ])('shows %s', (_, change, expected) => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    vi.stubGlobal('ResizeObserver', class { observe() { /* no layout in jsdom */ } disconnect() { /* nothing observed */ } });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    const card = { entry: { id: 'design', title: 'Design lead', aspect: 'design',
      descriptor: { charter: '', attributes: {}, model: { thinking: 'high', capabilityClass: 'frontier' } },
      activation: { teamMemberId: 'design', instanceId: 'prs_1', name: 'Alex', state: 'active', activationRevision: 1 } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] } as unknown as TeamMemberCard;
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [card]);
    fixture.componentRef.setInput('view', 'chart');
    fixture.componentRef.setInput('owner', true);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/workspaces/ws/team-members/instances/prs_1/profile')
      .flush({ ...profile, ...change });
    fixture.detectChanges();
    const lines = [...(fixture.nativeElement as HTMLElement).querySelectorAll('.node-meta:not(.node-state) > span')]
      .map(line => line.textContent?.trim());
    expect(lines).toEqual(expected ? [expected, 'v1'] : ['v1']);
    vi.unstubAllGlobals();
  });
});
