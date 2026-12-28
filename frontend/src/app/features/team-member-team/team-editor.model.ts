import type { TeamLook } from '../../domain/team/team-presentation';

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
  /** Only `card.acceptance`: absent means `shadow`, the members advise. */
  mode?: 'shadow' | 'act' | null;
  /** Only `card.acceptance`: cards of these kinds, modes or types always stay with the Owner. */
  ownerKeptCardKinds?: string[] | null;
}

/** Look and voice stay in the object, so that a save of the editor keeps them. */
export interface TeamDefinition extends TeamLook {
  schemaVersion: number;
  members: string[];
  relations: TeamRelation[];
  rights: TeamRight[];
  weeklyBudgetUsd?: number | null;
  /** Absent: the installation default applies (AGT-4985). */
  namingStrategy?: NamingStrategyValue | null;
}

export type NamingKind = 'V1' | 'V2' | 'V3' | 'V4' | 'V5';
export type NamingTheme = 'stars' | 'rivers' | 'minerals';
export interface NamingStrategy {
  kind: NamingKind;
  theme?: NamingTheme | null;
  names?: string[] | null;
  order?: 'in-order' | 'random' | null;
}
/** The team file form: V1 to V3 as a string, V4 and V5 as an object. */
export type NamingStrategyValue = NamingKind | NamingStrategy;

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
  installationNamingStrategy?: NamingStrategy | null;
}

export interface TeamCheck { issues: TeamIssue[] }
export interface TeamPublication extends TeamCheck { version: string }

export interface TemplatePreview {
  definition: TeamDefinition;
  members: TeamEditorMember[];
  planToken: string;
}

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

export const NAMING_KINDS: readonly { kind: NamingKind; label: string; examples: string }[] = [
  { kind: 'V1', label: 'Role and place', examples: 'Quality · AGT, Quality 2 · AGT' },
  { kind: 'V2', label: 'Neutral first names', examples: 'Quinn, Avery' },
  { kind: 'V3', label: 'Alliteration with the role', examples: 'Quinn for Quality, Robin for Review' },
  { kind: 'V4', label: 'Theme set', examples: 'Achernar, Achird' },
  { kind: 'V5', label: "The team's own list", examples: 'Cypress, Kestrel' },
];
export const NAMING_THEMES: readonly { theme: NamingTheme; label: string; examples: string }[] = [
  { theme: 'stars', label: 'Stars', examples: 'Achernar, Achird' },
  { theme: 'rivers', label: 'Rivers', examples: 'Amazon, Amur' },
  { theme: 'minerals', label: 'Minerals', examples: 'Quartz, Acanthite' },
];

/** Reads either team file form into one shape; null means the installation default. */
export function namingStrategyOf(value: NamingStrategyValue | null | undefined): NamingStrategy | null {
  if (!value) return null;
  return typeof value === 'string' ? { kind: value } : value;
}

/** Writes the team file form; V4 and V5 keep their theme or list. */
export function namingStrategyValue(strategy: NamingStrategy): NamingStrategyValue {
  if (strategy.kind === 'V4') return { kind: 'V4', theme: strategy.theme ?? 'stars' };
  if (strategy.kind === 'V5') {
    return { kind: 'V5', names: strategy.names ?? [], ...(strategy.order === 'random' ? { order: 'random' as const } : {}) };
  }
  return strategy.kind;
}

export function namingLabel(strategy: NamingStrategy | null | undefined): string {
  const kind = NAMING_KINDS.find(entry => entry.kind === strategy?.kind);
  if (!strategy || !kind) return 'V2 · Neutral first names';
  const theme = NAMING_THEMES.find(entry => entry.theme === strategy.theme);
  return `${strategy.kind} · ${kind.label}${strategy.kind === 'V4' && theme ? ' (' + theme.label.toLowerCase() + ')' : ''}`;
}

/** The team definition with the strategy set, or without the field for the installation default. */
export function withNamingStrategy(definition: TeamDefinition, value: NamingStrategyValue | null): TeamDefinition {
  const next: TeamDefinition = { ...definition, namingStrategy: value };
  if (value === null) delete next.namingStrategy;
  return next;
}
