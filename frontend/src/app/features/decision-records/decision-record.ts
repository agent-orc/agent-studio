type Influence = 'read' | 'cited' | 'decisive';

interface DecisionSource {
  kind: string;
  ref: string;
  revision: string;
  tokenCount?: number | null;
  project?: string | null;
  key?: string | null;
}

interface DecisionDecider {
  kind: 'owner' | 'team-member' | 'engine' | 'operator';
  identity: string;
  verdict: string;
  atUtc: string;
  shadow: boolean;
  model?: string | null;
  thinkingLevel?: string | null;
  readSources?: DecisionSource[] | null;
  citations?: { ref: string; weight: Exclude<Influence, 'read'>; quote: string; missingFromReadList: boolean }[] | null;
}

interface DecisionStep {
  atUtc: string;
  kind?: string;
  status?: DecisionRecord['status'];
  choice?: string | null;
  reasons?: string | null;
  deciders?: DecisionDecider[];
  teamChange?: TeamChange;
  teamHireApproval?: TeamHireApproval;
}

interface TeamChange {
  action: 'hire' | 'retire' | 'edit';
  before: unknown;
  after: unknown;
  weeklyCostChangeUsd: number;
}

interface TeamHireApproval {
  candidate: string;
  estimatedWeeklyUsd: number;
  currentWeeklyUsd: number;
  weeklyBudgetUsd: number | null;
}

export interface TeamDecisionEntry {
  id: string;
  question: string;
  kind: 'team-change' | 'team-hire-approval';
  pinned: boolean;
}

export interface DecisionRecord {
  id: string;
  project?: string | null;
  question: string;
  status: 'open' | 'decided' | 'overridden';
  options: { id: string; label: string; description?: string | null }[];
  choice: string | null;
  reasons: string | null;
  sensitivity?: string | null;
  deciders: DecisionDecider[];
  timeline: DecisionStep[];
  versions?: { kind: string; id: string; version: string }[];
  places?: {
    cardKeys?: string[];
    teamMemberIds?: string[];
    magazineSlugs?: string[];
    dossierPaths?: string[];
    documentPaths?: string[];
    dossierEntries: { path: string; entryId: string; kind: 'decision' | 'gate' }[];
  };
}

export function decisionChoice(record: DecisionRecord, choice = record.choice): string {
  return record.options.find(option => option.id === choice)?.label ?? choice ?? 'Awaiting a choice';
}

export function decisionRecordUrl(id: string): string {
  return '/api/decision-records/' + encodeURIComponent(id);
}

export interface DecisionContext {
  canOverride: boolean;
  workspace: string | null;
  articles: { scope: string; slug: string; title: string }[];
}

interface Usage {
  calls: number;
  tokens: number;
  listUsd: number | null;
  missingUsage: number;
  unpricedTokens: number;
}

export interface DecisionCost {
  decisionId: string;
  ledgerAvailable: boolean;
  making: { total: Usage; byDecider: { key: string; label?: string | null; totals: Usage }[] };
  waiting: { affectedCards: number; totalMilliseconds: number; cards: {
    card: string; link: string; milliseconds: number; held: boolean;
  }[] };
  consequences: { total: Usage; items: { kind: string; id: string; link: string; usage: Usage }[] };
  aftermath?: { card: string; link: string; reviewOutcome: string | null; reviewedAt: string | null; linkedBugs: string[] }[];
}

interface SourceRow {
  id: string;
  source: DecisionSource;
  readers: { identity: string; kind: DecisionDecider['kind']; influence: Influence }[];
}

const strength: Record<Influence, number> = { read: 0, cited: 1, decisive: 2 };

export function sourceRows(deciders: DecisionDecider[]): SourceRow[] {
  const rows = new Map<string, SourceRow>();
  for (const decider of deciders) {
    for (const source of decider.readSources ?? []) {
      const id = JSON.stringify([source.kind, source.ref, source.revision, source.project, source.key]);
      const row = rows.get(id) ?? { id, source, readers: [] };
      const influence = (decider.citations ?? []).reduce<Influence>((weight, citation) =>
        citation.ref === source.ref && !citation.missingFromReadList && strength[citation.weight] > strength[weight]
          ? citation.weight : weight, 'read');
      const reader = row.readers.find(person => person.identity === decider.identity && person.kind === decider.kind);
      if (!reader) row.readers.push({ identity: decider.identity, kind: decider.kind, influence });
      else if (strength[influence] > strength[reader.influence]) reader.influence = influence;
      rows.set(id, row);
    }
  }
  return [...rows.values()];
}
