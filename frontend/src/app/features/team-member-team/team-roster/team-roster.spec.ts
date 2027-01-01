import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import type { TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { TeamRosterComponent } from './team-roster';

const profile = { memberSinceUtc: '2026-12-27T10:00:00Z', decisions: { count: 0, accepted: 0, overridden: 0, acceptancePercent: null },
  models: [], lastContext: null, costs: { lastSessionUsd: null, thisWeekPricedUsd: 0, thisWeekUnknownPriceSessions: 0 } };

describe('TeamRosterComponent', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('keeps the card elements when a refresh changes the order of the members', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    vi.stubGlobal('ResizeObserver', class { observe() { /* no layout in jsdom */ } disconnect() { /* nothing observed */ } });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    const card = (id: string) => ({ entry: { id, title: id, aspect: id, descriptor: { charter: '' },
      activation: { teamMemberId: id, instanceId: id, name: id, state: 'active', activationRevision: 1 } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] }) as unknown as TeamMemberCard;
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [card('first'), card('second')]);
    fixture.componentRef.setInput('view', 'chart');
    const host = fixture.nativeElement as HTMLElement;
    document.body.append(host);
    fixture.detectChanges();
    const second = host.querySelector<HTMLElement>('[data-testid="team-node-second"]')!;
    const tier = second.closest('section');
    fixture.componentRef.setInput('cards', [card('second'), card('first')]);
    fixture.detectChanges();
    expect(host.querySelector('[data-testid="team-node-second"]')).toBe(second);
    expect(second.closest('section')).toBe(tier);
    host.remove();
  });

  it('shows the picture of the team file, and the monogram without one or when it does not load', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    vi.stubGlobal('ResizeObserver', class { observe() { /* no layout in jsdom */ } disconnect() { /* nothing observed */ } });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    const card = (name: string, presentation?: object) => ({ entry: { id: name, title: name, aspect: 'design', descriptor: { charter: '' },
      activation: { teamMemberId: name, instanceId: name, name, state: 'active', activationRevision: 1, presentation } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] }) as unknown as TeamMemberCard;
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [card('Quinn Berg', { portraitUrl: '/api/workspaces/ws/portraits/abc' }), card('Mara Lund')]);
    fixture.componentRef.setInput('view', 'chart');
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const frames = () => ['[data-testid="team-node-Quinn Berg"]', '[data-testid="team-node-Mara Lund"]', '.inspector-heading']
      .map(place => host.querySelector(`${place} .initials`)!)
      .map(frame => frame.querySelector('img')?.getAttribute('src') ?? frame.textContent!.trim());
    expect(frames()).toEqual(['/api/workspaces/ws/portraits/abc', 'ML', '/api/workspaces/ws/portraits/abc']);
    host.querySelectorAll('img').forEach(image => image.dispatchEvent(new Event('error')));
    fixture.detectChanges();
    expect(frames()).toEqual(['QB', 'ML', 'QB']);
  });

  it('ends the panel of a member with the way to look and voice, for the Owner only', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    vi.stubGlobal('ResizeObserver', class { observe() { /* no layout in jsdom */ } disconnect() { /* nothing observed */ } });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [{ entry: { id: 'mara', title: 'Mara', aspect: 'design', descriptor: { charter: '' },
      activation: { teamMemberId: 'mara', instanceId: 'mara', name: 'Mara', state: 'active', activationRevision: 1 } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] } as unknown as TeamMemberCard]);
    fixture.componentRef.setInput('view', 'chart');
    fixture.componentRef.setInput('looks', new Map([['mara', { href: '#/apps/look-and-voice/ws/mara', summary: 'Flowers · Short' }]]));
    const row = () => {
      fixture.detectChanges();
      return (fixture.nativeElement as HTMLElement).querySelector('aside')!.lastElementChild!;
    };
    expect(row().getAttribute('data-testid')).not.toBe('team-member-look');
    fixture.componentRef.setInput('owner', true);
    expect(row().getAttribute('data-testid')).toBe('team-member-look');
    expect(row().getAttribute('href')).toBe('#/apps/look-and-voice/ws/mara');
    expect(row().querySelector('small')?.textContent).toBe('Flowers · Short');
  });

  it.each([
    ['the planned model before the first run', { plannedModel: { model: 'Model A', thinkingLevel: 'high' } }, 'Model A planned'],
    ['the last used model after a run', { plannedModel: null,
      models: [{ model: 'Model B', thinkingLevel: null, fromUtc: '2026-12-27T10:00:00Z', toUtc: null, decisions: 0 }] }, 'Model B'],
    ['no model without a known route', { plannedModel: null }, null],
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
    fixture.componentRef.setInput('view', 'members');
    fixture.componentRef.setInput('owner', true);
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/workspaces/ws/team-members/instances/prs_1/profile')
      .flush({ ...profile, ...change });
    fixture.detectChanges();
    const cells = [...(fixture.nativeElement as HTMLElement).querySelectorAll('tbody td')].map(cell => cell.textContent?.trim());
    expect(cells.slice(1, 3)).toEqual([expected ?? '–', 'v1']);
    fixture.componentRef.setInput('view', 'chart');
    fixture.componentRef.setInput('departmentIds', new Set(['prs_1']));
    fixture.detectChanges();
    const node = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="team-node-design"]')!;
    expect(node.querySelector('small')?.textContent?.replace('\u00a0', ' ')).toBe('design · Department');
    expect(node.textContent).toContain('$0.00 / wk');
    expect(node.textContent).not.toMatch(/Model|v1/);
  });

  it('says why a member stands still instead of Active or Shadow, and keeps the state of every other member', () => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    const card = (id: string, state: string) => ({ entry: { id, title: id, aspect: id, descriptor: { charter: '' },
      activation: { teamMemberId: id, instanceId: id, name: id, state, activationRevision: 1 } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] }) as unknown as TeamMemberCard;
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [card('both', 'active'), card('failing', 'shadow'), card('ending', 'active'), card('paused', 'paused')]);
    fixture.componentRef.setInput('view', 'members');
    fixture.componentRef.setInput('standstill', { cases: [
      { kind: 'permission-ended', text: '', instanceIds: ['both', 'paused'] },
      { kind: 'permission-ending', text: '', instanceIds: ['ending'] },
      { kind: 'sessions-failed', text: '', instanceIds: ['both'] }, { kind: 'sessions-failed', text: '', instanceIds: ['failing'] },
    ] });
    fixture.detectChanges();
    const states = () => [...(fixture.nativeElement as HTMLElement).querySelectorAll('tbody td:last-child')].map(cell => cell.textContent?.trim());
    expect(states()).toEqual(['Permission ended', 'Sessions fail', 'Active', 'Paused']);
    fixture.componentRef.setInput('standstill', null);
    fixture.detectChanges();
    expect(states()).toEqual(['Active', 'Shadow', 'Active', 'Paused']);
  });

  it.each(['chart', 'members'] as const)('opens the menu of a member with one click on its name and selects it, in the view %s', view => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    vi.stubGlobal('ResizeObserver', class { observe() { /* no layout in jsdom */ } disconnect() { /* nothing observed */ } });
    const fixture = TestBed.createComponent(TeamRosterComponent);
    const card = (id: string) => ({ entry: { id, title: id, aspect: 'design', descriptor: { charter: '' },
      activation: { teamMemberId: id, instanceId: id, name: id, state: 'active', activationRevision: 1 } },
      used: 0, allowance: 0, report: null, highest: null, overdue: false, goals: [] }) as unknown as TeamMemberCard;
    fixture.componentRef.setInput('workspace', { id: 'ws', displayName: 'Studio', projects: [] } as unknown as RegistryWorkspaceListItem);
    fixture.componentRef.setInput('cards', [card('Mara'), card('Noa')]);
    fixture.componentRef.setInput('view', view);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    const noa = host.querySelector(`[data-testid="${view === 'chart' ? 'team-node' : 'team-card'}-Noa"]`)!;
    const name = noa.querySelector<HTMLButtonElement>('[data-testid="member-button"]')!;
    expect(host.querySelector('aside h2')?.textContent?.trim()).toBe('Mara');
    name.click();
    fixture.detectChanges();
    expect(name.getAttribute('aria-expanded')).toBe('true');
    expect(document.querySelector('[data-testid="member-menu-panel"]')?.getAttribute('aria-label')).toBe('Menu of Noa');
    expect(host.querySelector('aside h2')?.textContent?.trim()).toBe('Noa');
    fixture.destroy();
  });
});
