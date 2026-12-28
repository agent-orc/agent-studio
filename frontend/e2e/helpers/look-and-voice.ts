/** One team on a mocked backend, for the specs of the page "Look and voice" (AGT-5550) and of its entries. */
import type { Page } from '@playwright/test';
import { json, mockBackend } from './mobile-phone';

export const WORKSPACE = 'ws-default';
export const PROJECT = 'PROJ-001';
const NOW = '2026-12-28T09:00:00Z';

const ROLES = [
  { id: 'chief-of-staff', title: 'Chief of staff', name: 'Rowan' },
  { id: 'release-manager', title: 'Release manager', name: 'Casey' },
  { id: 'deployment-hosting', title: 'Deployment and hosting', name: 'Sam' },
  { id: 'quality-lead', title: 'Quality lead', name: 'Jordan' },
  { id: 'review-lead', title: 'Review', name: 'Riley' },
  { id: 'cost-controller', title: 'Cost controller', name: 'Quinn' },
  { id: 'design-lead', title: 'Design lead', name: 'Alex' },
  { id: 'chronicler', title: 'Chronicler', name: 'Morgan' },
];

/** The last two entries of the team file come first, so the page has to order the members itself. */
export const MEMBERS = [6, 7, 0, 1, 2, 3, 4, 5].map(index => ({ ...ROLES[index], member: `TMI-${index + 1}` }));

const descriptor = (role: typeof ROLES[number]) => ({ title: role.title, charter: `Answers for the area ${role.title.toLowerCase()} and reports to the Owner.`,
  cadence: { report: 'P1D' }, budget: { tokensPerWeek: 120_000 } });

const instance = (role: typeof MEMBERS[number]) => ({
  teamMemberId: role.id, instanceId: role.member, roleId: role.id, name: role.name, displayName: role.name, handle: `@${role.name.toLowerCase()}`,
  previousHandles: [], nameHistory: [], state: 'active', descriptorRevision: '3', activationRevision: 2, place: { kind: 'workspace', id: WORKSPACE },
  allowance: { tokensPerWeek: 120_000 }, history: [], descriptor: descriptor(role),
});

/** A published team without any value for look and voice. */
export function teamDefinition(more: object = {}): Record<string, unknown> {
  return { schemaVersion: 1, members: MEMBERS.map(role => role.member),
    relations: MEMBERS.filter(role => role.id !== 'chief-of-staff').map(role => ({ kind: 'reports-to', from: role.member, to: 'TMI-1' })),
    rights: [], weeklyBudgetUsd: 40, ...more };
}

export function editorState(definition: object, version: string | null, presentationWrite = true): object {
  return {
    scope: { workspaceId: WORKSPACE }, owner: 'Studio Owner', definition, version, presentationWrite,
    members: MEMBERS.map(role => ({ id: role.member, name: role.name, handle: `@${role.name.toLowerCase()}`, previousHandles: [], roleId: role.id,
      role: role.title, revision: '3', state: 'active', place: { kind: 'workspace', id: WORKSPACE }, grantable: [] })),
    roles: ROLES.map(role => ({ id: role.id, title: role.title, revision: '3', availableSlots: 0 })),
    operations: [], workspaceMembers: [],
  };
}

const person = (role: 'owner' | 'operator') => ({ id: `u-${role}`, username: role, displayName: role === 'owner' ? 'Studio Owner' : 'Casey Operator', role,
  projects: [PROJECT], disabled: false, mustChangePassword: false });

/** Signs a person in with an account, as on a networked installation. */
export async function signIn(page: Page, role: 'owner' | 'operator'): Promise<void> {
  for (const path of ['**/api/auth/status', '**/api/v1/studio/auth/status']) {
    await page.route(path, route => json(route, { profile: 'networked', bootstrapRequired: false, authenticated: true, user: person(role) }));
  }
}

/** The mocked backend of the Team page and the settings, for the entries of "Look and voice". */
export async function mockTeamPages(page: Page, definition: object): Promise<{ errors: string[] }> {
  await page.clock.setFixedTime(new Date(NOW));
  const boot = await mockBackend(page);
  await signIn(page, 'owner');
  const root = `/api/workspaces/${WORKSPACE}/team-members`;
  await page.route(url => url.pathname.startsWith(root), route => {
    const path = new URL(route.request().url()).pathname;
    if (path === root) {
      return json(route, { workspaceId: WORKSPACE, modelCategories: ['Economy', 'Balanced'], instances: MEMBERS.map(instance),
        teamMembers: MEMBERS.map(role => ({ id: role.id, title: role.title, aspect: role.id, kind: 'team-member', revision: '3', source: 'catalogue',
          adoptableRevision: null, descriptor: descriptor(role), activation: null })) });
    }
    if (path === `${root}/budget`) return json(route, { poolTokens: 960_000, usedTokens: 84_000, startUtc: NOW, endUtc: NOW, teamMembers: {}, goals: [] });
    if (path.endsWith('/profile')) return route.fulfill({ status: 404, json: {} });
    return json(route, []);
  });
  await page.route('**/api/versions/history/**', route => json(route, { kind: 'team', id: WORKSPACE, current: null, entries: [] }));
  await page.route('**/team/load', route => json(route, editorState(definition, 'a'.repeat(40))));
  await page.route('**/morning-round/settings', route => json(route, { enabled: false, days: 'working', start: '07:00', tokenLimit: 200_000, tokensUsedToday: 0, nextRunUtc: null }));
  return boot;
}
