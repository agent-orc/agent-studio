export interface PersonaEntry {
  id: string; title: string; aspect: string; kind: string; revision: string;
  source?: 'catalogue' | 'fork';
  adoptableRevision: string | null;
  descriptor: PersonaRoleDescriptor;
  activation: PersonaInstance | null;
}
interface PersonaRoleDescriptor {
  title?: string; charter: string; cadence: { report: string }; budget: { tokensPerWeek: number };
  attributes: PersonaAttributes; places?: ('installation' | 'workspace' | 'project')[]; maxPerPlace?: number;
  dispatch?: { strategy: { id: string; revision: string }; mode: string; parameters: Record<string, unknown> };
}
export interface PersonaInstance {
  personaId: string; instanceId?: string; roleId?: string; displayName?: string; handle?: string;
  place?: { kind: 'installation' | 'workspace' | 'project'; id: string };
  descriptor?: PersonaRoleDescriptor; state: string; descriptorRevision: string;
  activationRevision: number; attributes: PersonaAttributes; allowance: { tokensPerWeek: number };
  history: { at: string; action: string; state: string; descriptorRevision: string }[];
}

export interface PersonaAttributes { focus: Record<string, number> | null; autonomy: string; riskAppetite: string;
  thoroughness: number; signalThreshold: number }
export interface PersonaRate { numerator: number; denominator: number; percent: number | null }
export interface PersonaStatsWindow { window: string; activationRevision: number | null; raised: number;
  accepted: number; rejected: number; duplicate: number; open: number; acceptance: PersonaRate;
  cards: { promoted: number; completed: number; open: number; rejectedInReview: number; archivedWithoutDelivery: number };
  tokens: number; pricedCostUsd: number; unknownPriceSessions: number; costPerAcceptedUsd: number | null;
  medianResponseHours: number | null; p90ResponseHours: number | null; punctuality: PersonaRate;
  calibration: number | null; misses: number; tooFewDecisions: boolean }
export interface PersonaSheet { experience: number; rank: string; eligibility: string;
  windows: PersonaStatsWindow[]; revisions: PersonaStatsWindow[]; value: PersonaValue | null;
  nextWake?: PersonaWake | null }
export const personaWakeLabels = { 'base-rhythm': 'Base rhythm', 'self-set': 'Self-set', alarm: 'Alarm' } as const;
export interface PersonaWake { atUtc: string; cause: keyof typeof personaWakeLabels }
export type DepartmentStatus = 'good' | 'watch' | 'bad';
export interface PersonaFigure {
  name: string; value: number; unit: string; source: string;
  trend: { direction: 'up' | 'flat' | 'down'; previousValue: number; previousAt: string } | null;
}
export interface PersonaValue { weightedAcceptedPer100kTokens: number | null; costPerAcceptedUsd: number | null;
  teamMedianWeightedPer100kTokens: number | null; teamMedianCostPerAcceptedUsd: number | null;
  noisePercent: number | null; noiseNumerator: number; raised: number; useful: number; notUseful: number;
  misses: { name: string; source: string; sourceId: string; url: string; importance: number }[];
  outcomes: { itemId: string; taskKey: string; title: string; outcome: string; url: string }[];
  suggestions: { kind: string; reason: string }[]; showRevisionComparison: boolean }
export interface PersonaReportRating { reportId: string; rating: 'useful' | 'not-useful' }
export interface PersonaItem { id: string; personaId: string; instanceId?: string; roleId: string; kind: string; title: string;
  body: string; importance: number; state: string; createdAtUtc: string; deadlineUtc?: string | null;
  impact: number; urgency: number; confidence: number; floor: number; draftCard?: boolean;
  dossierKey?: string | null; dossierSection?: string | null; draftTitle?: string | null; draftPrompt?: string | null;
  deferredUntilUtc?: string | null; promotedTaskKey?: string | null }
export interface PersonaReport { id: string; personaId: string; instanceId?: string; publishedAtUtc: string; state: string;
  status?: DepartmentStatus; statusReason?: string; figures?: PersonaFigure[];
  goalReports?: { projectId: string; key: string; state: string; trend: string }[];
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

export interface PersonaBudget { poolTokens: number; usedTokens: number; startUtc: string; endUtc: string;
  personas: Record<string, { allowanceTokens: number; usedTokens: number }>;
  instances?: Record<string, { allowanceTokens: number; usedTokens: number }> }
export interface PersonaCard { entry: PersonaEntry; used: number; allowance: number; report: PersonaReport | null;
  highest: number | null; overdue: boolean }
/** Open, draft and deferred items still take an owner decision; a deferred proposal stays decidable. */
export const isOpenPersonaItem = (item: PersonaItem): boolean =>
  item.state === 'open' || item.state === 'draft' || item.state === 'deferred';
export function belongsToPersona(entry: PersonaEntry, record: { personaId: string; instanceId?: string }): boolean {
  const instance = entry.activation;
  return instance?.instanceId && record.instanceId
    ? instance.instanceId === record.instanceId
    : (instance?.personaId ?? entry.id) === record.personaId;
}

export function personaCards(entries: PersonaEntry[], budget: PersonaBudget | null,
  items: PersonaItem[], reports: PersonaReport[], now = new Date()): PersonaCard[] {
  return entries.filter(entry => !!entry.activation).map(entry => {
    const active = entry.activation!;
    const report = reports.filter(row => belongsToPersona(entry, row))
      .sort((a, b) => b.publishedAtUtc.localeCompare(a.publishedAtUtc))[0] ?? null;
    const highest = items.filter(row => belongsToPersona(entry, row) && isOpenPersonaItem(row))
      .reduce<number | null>((max, row) => Math.max(max ?? 0, row.importance), null);
    const balance = (active.instanceId ? budget?.instances?.[active.instanceId] : undefined)
      ?? budget?.personas[active.personaId];
    const allowance = balance?.allowanceTokens ?? active.allowance.tokensPerWeek;
    const used = balance?.usedTokens ?? 0;
    const period = Number(entry.descriptor.cadence.report.match(/^P(\d+)D$/)?.[1] ?? 7);
    const overdue = active.state !== 'inactive' && active.state !== 'paused' && active.state !== 'retired'
      && (!report || now.getTime() - Date.parse(report.publishedAtUtc) > period * 86_400_000);
    return { entry, report, highest, allowance, used, overdue };
  });
}
export function poolTotals(cards: PersonaCard[], pool: number) {
  const allocated = cards.reduce((sum, card) => sum + card.allowance, 0);
  const used = cards.reduce((sum, card) => sum + card.used, 0);
  return { used, allocated, unallocated: Math.max(0, pool - allocated), pool };
}
