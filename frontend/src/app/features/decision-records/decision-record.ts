interface DecisionDecider {
  kind: 'owner' | 'team-member' | 'engine' | 'operator';
  identity: string;
  verdict: string;
  atUtc: string;
  shadow: boolean;
  model?: string | null;
  thinkingLevel?: string | null;
}

export interface DecisionRecord {
  id: string;
  question: string;
  status: 'open' | 'decided' | 'overridden';
  options: { id: string; label: string; description?: string | null }[];
  choice: string | null;
  reasons: string | null;
  deciders: DecisionDecider[];
  timeline: { atUtc: string }[];
  places?: { dossierEntries: { path: string; entryId: string; kind: 'decision' | 'gate' }[] };
}

export function decisionChoice(record: DecisionRecord): string {
  return record.options.find(option => option.id === record.choice)?.label
    ?? record.choice
    ?? 'Awaiting a choice';
}

export function decisionRecordUrl(id: string): string {
  return '/api/decision-records/' + encodeURIComponent(id);
}
