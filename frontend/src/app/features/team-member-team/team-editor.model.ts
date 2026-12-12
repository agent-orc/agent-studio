export interface TeamScope {
  workspaceId: string;
  projectId?: string | null;
}

export const TEAM_LAYERS = [
  { id: 'hierarchy', label: 'Hierarchy' },
  { id: 'communication', label: 'Communication' },
  { id: 'decisions', label: 'Decisions' },
] as const;
export type TeamLayer = typeof TEAM_LAYERS[number]['id'];

export const TEAM_RELATIONS = {
  'reports-to': { label: 'Reports to', layer: 'hierarchy' },
  'escalates-to': { label: 'Escalates to', layer: 'hierarchy' },
  'informs': { label: 'Informs', layer: 'communication' },
  'hands-off-to': { label: 'Hands off to', layer: 'communication' },
  'second-opinion-for': { label: 'Second opinion for', layer: 'decisions' },
  'decides-disputes-of': { label: 'Decides disputes of', layer: 'decisions' },
} as const satisfies Record<string, { label: string; layer: TeamLayer }>;
export type RelationKind = keyof typeof TEAM_RELATIONS;
export const RELATION_KINDS = Object.keys(TEAM_RELATIONS) as RelationKind[];

export interface TeamRelation {
  kind: RelationKind;
  from: string;
  to: string;
  targetTeam?: 'workspace' | null;
  what?: string | null;
  when?: string | null;
}

export const TEAM_RIGHTS = {
  'alone': 'Alone',
  'with-second-opinion': 'With second opinion',
  'upward-only': 'Upward only',
  'owner-only': 'Owner only',
} as const;
export type RightMode = keyof typeof TEAM_RIGHTS;
export const RIGHT_MODES = Object.keys(TEAM_RIGHTS) as RightMode[];

export interface TeamRight {
  decisionKind: string;
  right: RightMode;
  holder: string;
  team: TeamScope;
}

export interface TeamDefinition {
  schemaVersion: number;
  members: string[];
  relations: TeamRelation[];
  rights: TeamRight[];
  weeklyBudgetUsd?: number | null;
}

export interface TeamIssue {
  severity: 'error' | 'warning';
  code: string;
  message: string;
  memberIds: string[];
}

export interface TeamEditorMember {
  id: string;
  name: string;
  handle: string;
  previousHandles: string[];
  roleId: string;
  role: string;
  revision: string;
  state: string;
  place: { kind: string; id: string } | null;
  grantable: string[];
}

interface TeamEditorRole { id: string; title: string; revision: string; availableSlots: number }
export interface TeamEditorOperation { id: string; title: string; ownerOnly: boolean }

export function isTeamGrant(id: string): boolean {
  return id === 'team.hire' || id === 'team.edit';
}

export interface TeamEditorState {
  scope: TeamScope;
  owner: string;
  definition: TeamDefinition;
  version: string | null;
  members: TeamEditorMember[];
  roles: TeamEditorRole[];
  operations: TeamEditorOperation[];
  workspaceMembers: string[];
}

export interface TeamCheck { issues: TeamIssue[] }
export interface TeamPublication extends TeamCheck { version: string }

export interface RelationDraft {
  from: string;
  to: string;
  kind?: RelationKind;
  targetTeam?: 'workspace' | null;
  what?: string | null;
  when?: string | null;
  index?: number;
}

export function editorPath(scope: TeamScope): string {
  return scope.projectId
    ? `/api/projects/${encodeURIComponent(scope.projectId)}/team`
    : `/api/workspaces/${encodeURIComponent(scope.workspaceId)}/team`;
}

export function holdsRight(member: TeamEditorMember, right: TeamRight): boolean {
  return member.handle === right.holder || member.previousHandles.includes(right.holder);
}

export function editorMemberMessage(failure: unknown, fallback: string): string {
  const body = (failure as { error?: { message?: string; detail?: string } } | null)?.error;
  return body?.message || body?.detail || fallback;
}

export function teamEditorProject(route: string | null): string | null | undefined {
  if (route === 'editor') return null;
  return route?.startsWith('editor:') ? route.slice('editor:'.length) : undefined;
}
