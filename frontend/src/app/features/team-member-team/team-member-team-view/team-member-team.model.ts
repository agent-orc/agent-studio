import type { TeamMemberRoleField } from '../team-member-role-update/team-member-role-update.model';

export interface TeamMemberEntry {
  id: string; title: string; aspect: string; kind: string; revision: string;
  source?: 'catalogue' | 'fork';
  adoptableRevision: string | null;
  /** The fields of the adoptable revision that wait for the Owner; absent when none do. */
  needsOwner?: TeamMemberRoleField[] | null;
  descriptor: TeamMemberRoleDescriptor;
  activation: TeamMemberInstance | null;
}
interface TeamMemberRoleDescriptor {
  title?: string; charter: string; cadence: { report: string }; budget: { tokensPerWeek: number };
  attributes: TeamMemberAttributes; places?: ('installation' | 'workspace' | 'project')[]; maxPerPlace?: number;
  model?: { thinking: string; capabilityClass?: string | null };
  dispatch?: { strategy: { id: string; revision: string }; mode: string; parameters: Record<string, unknown> };
}
export interface TeamMemberInstance {
  teamMemberId: string; instanceId?: string; roleId?: string; name?: string; displayName?: string; handle?: string;
  previousHandles?: string[]; nameHistory?: TeamMemberNameEvent[];
  place?: { kind: 'installation' | 'workspace' | 'project'; id: string };
  descriptor?: TeamMemberRoleDescriptor; state: string; descriptorRevision: string;
  activationRevision: number; attributes: TeamMemberAttributes; allowance: { tokensPerWeek: number };
  /** The Owner's overrides; a model category set here replaces the Agent role's. */
  settings?: { attributes?: { modelCategory?: string | null } | null } | null;
  history: TeamMemberHistoryEvent[]; needsOwner?: TeamMemberRoleField[] | null;
  activatedAt?: string; pausedAt?: string | null; deactivatedAt?: string | null;
  /** Line and picture from the team file; absent without values. */
  presentation?: { line?: string; portraitUrl?: string };
}

export interface TeamMemberHistoryEvent {
  at: string; actor?: string; action: string; state: string; descriptorRevision: string;
  /** Only on `adopted`: a revision the member took over by itself. */
  previousRevision?: string; changedFields?: string[];
}

/** The state the member's page names below the name; a serving member needs no line. */
export function memberStop(member: TeamMemberInstance | null): { label: string; since: string | null } | null {
  switch (member?.state) {
    case 'inactive': return { label: 'Deactivated', since: member.deactivatedAt ?? null };
    case 'paused': return { label: 'Paused', since: member.pausedAt ?? null };
    default: return null;
  }
}

interface TeamMemberNameEvent {
  at: string; actor: string; action: 'rename' | 'backfill'; oldName: string; newName: string;
}

export function shortMemberName(name: string, roleId: string, role: string): string {
  return `${name} (${roleId === 'quality-lead' ? 'Quality' : role})`;
}

export function longMemberName(name: string, role: string, place: string): string {
  const end = ` · ${place}`;
  const givenName = place && name.endsWith(end) ? name.slice(0, -end.length) : name;
  return [givenName, role, place].filter(Boolean).join(' · ');
}

export function matchesMemberName(entry: TeamMemberEntry, query: string): boolean {
  const member = entry.activation;
  return [entry.title, member?.handle, ...(member?.previousHandles ?? []),
    ...(member?.nameHistory ?? []).map(change => change.oldName)]
    .some(value => value?.toLowerCase().includes(query));
}

export interface TeamMemberAttributes { focus: Record<string, number> | null; autonomy: string; riskAppetite: string;
  thoroughness: number; signalThreshold: number }
interface TeamMemberRate { numerator: number; denominator: number; percent: number | null }
export interface TeamMemberStatsWindow { window: string; activationRevision: number | null; raised: number;
  accepted: number; rejected: number; duplicate: number; open: number; acceptance: TeamMemberRate;
  cards: { promoted: number; completed: number; open: number; rejectedInReview: number; archivedWithoutDelivery: number };
  tokens: number; pricedCostUsd: number; unknownPriceSessions: number; costPerAcceptedUsd: number | null;
  medianResponseHours: number | null; p90ResponseHours: number | null; punctuality: TeamMemberRate;
  calibration: number | null; misses: number; tooFewDecisions: boolean }
export interface TeamMemberSheet { experience: number; rank: string; eligibility: string;
  windows: TeamMemberStatsWindow[]; revisions: TeamMemberStatsWindow[]; value: TeamMemberValue | null;
  nextWake?: TeamMemberWake | null; sessions?: TeamMemberSheetSession[] }
export interface TeamMemberSheetSession { key: string; wakeCause: string | null; state: string; reason: string | null;
  createdAtUtc: string; lastNoCallAtUtc: string | null; noCalls: { atUtc: string; reason: string }[];
  /** The server's sentence for the reason of a waiting session. */
  reasonText?: string | null;
  /** Set when the row stands for several sessions in a row that wait for the same reason (AGT-5391). */
  waitingSinceUtc?: string | null;
  refusedAnswers?: { id: string; atUtc: string; detail: string; url: string | null }[] }
export const teamMemberWakeLabels = { 'base-rhythm': 'Base rhythm', 'self-set': 'Self-set', alarm: 'Alarm' } as const;
export interface TeamMemberWake { atUtc: string; cause: keyof typeof teamMemberWakeLabels }
export type DepartmentStatus = 'good' | 'watch' | 'bad';
export interface TeamMemberFigure {
  name: string; value: number; unit: string; source: string;
  trend: { direction: 'up' | 'flat' | 'down'; previousValue: number; previousAt: string } | null;
}
interface TeamMemberValue { weightedAcceptedPer100kTokens: number | null; costPerAcceptedUsd: number | null;
  teamMedianWeightedPer100kTokens: number | null; teamMedianCostPerAcceptedUsd: number | null;
  noisePercent: number | null; noiseNumerator: number; raised: number; useful: number; notUseful: number;
  misses: { name: string; source: string; sourceId: string; url: string; importance: number }[];
  outcomes: { itemId: string; taskKey: string; title: string; outcome: string; url: string }[];
  suggestions: { kind: string; reason: string }[]; showRevisionComparison: boolean }
export interface TeamMemberReportRating { reportId: string; rating: 'useful' | 'not-useful' }
export interface TeamMemberItem { id: string; teamMemberId: string; instanceId?: string; roleId: string; kind: string; title: string;
  body: string; importance: number; state: string; createdAtUtc: string; deadlineUtc?: string | null;
  impact: number; urgency: number; confidence: number; floor: number; draftCard?: boolean;
  dossierKey?: string | null; dossierSection?: string | null; draftTitle?: string | null; draftPrompt?: string | null;
  deferredUntilUtc?: string | null; promotedTaskKey?: string | null; environmentPaths?: readonly string[] }
export interface TeamMemberReport { id: string; teamMemberId: string; instanceId?: string; publishedAtUtc: string; state: string;
  status?: DepartmentStatus; statusReason?: string; figures?: TeamMemberFigure[];
  goalReports?: { projectId: string; key: string; state: string; trend: string }[];
  wouldHaveDone?: { kind: string; description: string }[]; shadowNotes?: string[];
  template: string; reason: string; openItems: { itemId: string; title: string; importance: number; body?: string | null }[];
  sourcesRead: string[]; sourcesMissing: string[]; tokensUsed: number; sessionsUsed?: number }
export interface SteeringActivationPreview {
  workspaceId: string;
  projectName: string | null;
  confirmation: string | null;
  unavailableReason: string | null;
  scope: {
    projectId: string;
    repository: string;
    area: string;
    allowedPaths: string[];
    allowance: {
      tokensPerWeek: number;
      sessionsPerWeek: number;
      proposalsPerWeek: number;
      draftCardsPerWeek: number;
      minutesPerSession: number;
    };
    descriptorRevision: string;
    roleRevision: string;
    grantRevision: string;
  } | null;
  evidence: {
    source: string;
    status: 'retained-green-receipts' | 'retained-stage-receipts' | 'retained-cases' | 'retained-reports'
      | 'linked-after-activation' | 'missing' | 'unavailable';
    retainedCount: number | null;
    latestAtUtc: string | null;
  }[];
}

/** Goal sessions of this week; they stay outside the member's own weekly figures. */
export interface TeamMemberBudgetGoal { instanceId: string; teamMemberId: string; project: string; key: string;
  sessions: number; tokens: number }
export interface TeamMemberBudget { poolTokens: number; usedTokens: number; startUtc: string; endUtc: string;
  teamMembers: Record<string, { allowanceTokens: number; usedTokens: number }>;
  instances?: Record<string, { allowanceTokens: number; usedTokens: number }>; goals?: TeamMemberBudgetGoal[] }
export interface TeamMemberCard { entry: TeamMemberEntry; used: number; allowance: number; report: TeamMemberReport | null;
  highest: number | null; overdue: boolean; goals: TeamMemberBudgetGoal[] }
export const teamMemberItemStateTone = (item: TeamMemberItem): 'warning' | 'neutral' =>
  item.kind === 'decision-request' && item.state === 'open' ? 'warning' : 'neutral';

/** Open, draft and deferred items still take an owner decision; a deferred proposal stays decidable. */
export const isOpenTeamMemberItem = (item: TeamMemberItem): boolean =>
  item.state === 'open' || item.state === 'draft' || item.state === 'deferred';
export function belongsToTeamMember(entry: TeamMemberEntry, record: { teamMemberId: string; instanceId?: string }): boolean {
  const instance = entry.activation;
  return instance?.instanceId && record.instanceId
    ? instance.instanceId === record.instanceId
    : (instance?.teamMemberId ?? entry.id) === record.teamMemberId;
}

export function teamMemberCards(entries: TeamMemberEntry[], budget: TeamMemberBudget | null,
  items: TeamMemberItem[], reports: TeamMemberReport[], now = new Date()): TeamMemberCard[] {
  return entries.filter(entry => !!entry.activation).map(entry => {
    const active = entry.activation!;
    const report = reports.filter(row => belongsToTeamMember(entry, row))
      .sort((a, b) => b.publishedAtUtc.localeCompare(a.publishedAtUtc))[0] ?? null;
    const highest = items.filter(row => belongsToTeamMember(entry, row) && isOpenTeamMemberItem(row))
      .reduce<number | null>((max, row) => Math.max(max ?? 0, row.importance), null);
    const balance = (active.instanceId ? budget?.instances?.[active.instanceId] : undefined)
      ?? budget?.teamMembers[active.teamMemberId];
    const allowance = balance?.allowanceTokens ?? active.allowance.tokensPerWeek;
    const used = balance?.usedTokens ?? 0;
    const goals = (budget?.goals ?? []).filter(goal => belongsToTeamMember(entry, goal));
    const period = Number(entry.descriptor.cadence.report.match(/^P(\d+)D$/)?.[1] ?? 7);
    // Without a report the first period starts with the activation; an unknown start is never overdue.
    const start = Date.parse(report?.publishedAtUtc ?? active.activatedAt ?? '');
    const overdue = active.state !== 'inactive' && active.state !== 'paused' && active.state !== 'retired'
      && now.getTime() - start > period * 86_400_000;
    return { entry, report, highest, allowance, used, overdue, goals };
  });
}
export const goalBudgetLine = (goal: TeamMemberBudgetGoal): string =>
  `Goal ${goal.key}: ${goal.sessions.toLocaleString('en-US')} ${goal.sessions === 1 ? 'session' : 'sessions'}, `
  + `${goal.tokens.toLocaleString('en-US')} tokens this week`;
export function poolTotals(cards: TeamMemberCard[], pool: number) {
  const allocated = cards.reduce((sum, card) => sum + card.allowance, 0);
  const used = cards.reduce((sum, card) => sum + card.used, 0);
  return { used, allocated, unallocated: Math.max(0, pool - allocated), pool };
}

/** One entry per installed member; a role without a member keeps its own entry. */
export function instanceEntries(roles: TeamMemberEntry[], instances?: TeamMemberInstance[]): TeamMemberEntry[] {
  if (!instances) return roles;
  const byRole = new Map(roles.map(role => [role.id, role]));
  return [...roles.filter(role => !role.activation), ...instances.flatMap(instance => {
    const role = byRole.get(instance.roleId ?? instance.teamMemberId);
    if (!role) return [];
    const primary = role.activation?.instanceId === instance.instanceId;
    return [{
      ...role,
      id: primary ? role.id : instance.instanceId ?? instance.teamMemberId,
      title: instance.displayName ?? role.title,
      descriptor: instance.descriptor ?? role.descriptor,
      adoptableRevision: primary ? role.adoptableRevision
        : instance.descriptorRevision !== role.revision ? role.revision : null,
      needsOwner: primary ? role.needsOwner : instance.needsOwner,
      activation: instance,
    }];
  })];
}
