export type Value = string | number | boolean | Record<string, unknown> | null;

export interface Standard {
  id: string;
  type: 'integer' | 'boolean' | 'string' | 'object';
  standard: Value;
  builtIn: Value;
  following: number;
  own: { project: string; value: Value }[];
  ownerOnly: boolean;
  secondFactor: boolean;
}

export interface Snapshot<T> {
  version: number;
  settings: T[];
}

export interface Batch {
  id: string;
  atUtc: string;
  actor: string;
  project?: string;
  changes: { id: string; oldValue?: Value; newValue?: Value }[];
  reverts?: string;
}

export interface Plan {
  version: number;
  saved: boolean;
  changes: {
    id: string;
    ownerOnly: boolean;
    secondFactor: boolean;
    projects: { project: string; oldValue: Value; newValue: Value }[];
  }[];
}

interface Description {
  group?: string;
  label: string;
  hint: string;
  options?: string[];
}

// Display metadata only. The installation supplies the current values, types and access rules.
export const catalogue: Record<string, Description> = {
  briefCheck: { group: 'Before the start', label: 'Brief check', hint: 'Check that a card has enough detail before work starts.' },
  pickupMode: { label: 'Cards start', hint: 'Choose whether Studio picks up ready cards automatically.', options: ['auto', 'manual', 'paused'] },
  executionLocation: { label: 'Runs on', hint: 'Use local, a platform class or the name of an active runner.' },
  maxParallelism: { label: 'Cards at once', hint: 'Limit how many cards can run in parallel in one project.' },
  testing: { group: 'Review', label: 'Testing', hint: 'Choose how thoroughly Studio tests each delivery.', options: ['fast', 'balanced', 'strict'] },
  scopedReviewAfterFinding: { label: 'Focused review', hint: 'Review only the changed files after a finding.' },
  scopedReviewMaximumDeltaFiles: { label: 'File limit', hint: 'Set the most files a focused review can cover.' },
  requireDifferentReviewHost: { label: 'Different review host', hint: 'Run the review on a different host from the coding run.' },
  automaticFailureContinuationsEnabled: { label: 'Continue after failure', hint: 'Let Studio continue automatically after a failed run.' },
  maxDeliveredReviewRounds: { label: 'Delivered review rounds', hint: 'Limit review rounds after a delivery.' },
  maxReviewConcernRounds: { label: 'Review concerns', hint: 'Limit rounds spent resolving review concerns.' },
  maxAutoReissueAttempts: { label: 'Automatic retries', hint: 'Limit how often Studio can send a card back for another attempt.' },
  causeBreakerEnabled: { label: 'Error stop', hint: 'Pause work when the same cause blocks several attempts or cards.' },
  causeBreakerAttemptThreshold: { label: 'Attempt threshold', hint: 'Set how many attempts with the same cause trigger a stop.' },
  causeBreakerCardThreshold: { label: 'Card threshold', hint: 'Set how many cards with the same cause trigger a stop.' },
  causeBreakerWindowHours: { label: 'Time window', hint: 'Count repeated causes over this many hours.' },
  batchGate: { group: 'Merge', label: 'Batches', hint: 'Combine related cards for one integration check.' },
  autoPushStrategy: { label: 'Automatic push', hint: 'Choose when to push local commits.', options: ['never', 'on-completed', 'always-immediate'] },
  integrationGateReviewReuse: { label: 'Reuse reviews', hint: 'Allow the integration check to use an earlier review.' },
  acceptanceRailMayAccept: { group: 'Acceptance', label: 'Auto-accept', hint: 'Let the acceptance rail accept cards that meet its criteria.' },
  deployClass: { group: 'Going live', label: 'Deploy approval', hint: 'Choose which approval rules apply to deployment.', options: ['K1', 'K2', 'K3'] },
  betaReleaseBy: { label: 'Beta release', hint: 'Choose who can approve a beta release.', options: ['owner', 'release-manager'] },
  holdAutomatic: { label: 'Hold automatic deploys', hint: 'Pause automatic deployments until the hold is lifted.' },
  quickChanges: { label: 'Quick changes', hint: 'Choose which releases can take the quick path.', options: ['off', 'beta', 'beta-and-master'] },
  quickScope: { label: 'Quick change scope', hint: 'Choose which parts of Studio can use quick changes.', options: ['interface', 'interface-and-server'] },
  quickChangeGoal: { label: 'Quick change goal', hint: 'Set the target for quick changes.' },
  quickChangeHoldLine: { label: 'Quick change hold line', hint: 'Hold quick changes below this threshold.' },
  releaseAfterGreenDeploy: { label: 'Release after green deploy', hint: 'Release cards after a successful production deployment.' },
  autonomyLevel: { group: 'Limits', label: 'Autonomy', hint: 'Set how much the orchestrator can decide on its own.' },
  codingEmergencyLimitSeconds: { label: 'Coding time limit', hint: 'Stop a coding run after this many seconds.' },
  waitOnQuotaEnabled: { label: 'Wait for quota', hint: 'Allow a run to wait for its quota to reset.' },
  waitOnQuotaThresholdMinutes: { label: 'Quota wait limit', hint: 'Set the longest wait for a quota reset in minutes.' },
  crashRecoveryEnabled: { label: 'Crash recovery', hint: 'Resume interrupted work after a crash.' },
  dailyUpdateAloud: { group: 'Speech', label: 'Daily update', hint: 'Read the daily update aloud.' },
  readMorningRoundAloud: { label: 'Morning round', hint: 'Read the morning round aloud.' },
  voiceConversation: { label: 'Voice conversation', hint: 'Allow spoken conversations with Studio.' },
};

export const columns = ['acceptanceRailMayAccept', 'deployClass', 'pickupMode', 'executionLocation', 'maxParallelism', 'batchGate', 'testing', 'causeBreakerEnabled'];

function changedFields(value: Record<string, unknown>, other: Record<string, unknown>) {
  const keys = new Set([...Object.keys(value), ...Object.keys(other)]);
  return Array.from(keys).filter(key => JSON.stringify(value[key]) !== JSON.stringify(other[key]));
}

function fieldLabel(key: string): string {
  const field = key.replace(/([A-Z])/g, ' $1').toLowerCase();
  return field.charAt(0).toUpperCase() + field.slice(1);
}

function formatOption(value: unknown): string {
  return typeof value === 'boolean' ? display(value) : JSON.stringify(value ?? null);
}

export function display(value: Value | undefined, ...references: (Value | undefined)[]): string {
  if (value == null) return 'Inherited';
  if (typeof value === 'boolean') return value ? 'On' : 'Off';
  if (typeof value === 'object') {
    // Batch records contain many defaults. Show the switch and only the options that differ.
    const options = new Set<string>();
    for (const other of references) {
      if (other && typeof other === 'object') {
        for (const key of changedFields(value, other)) options.add(key);
      }
    }
    options.delete('enabled');
    const details = Array.from(options, key => fieldLabel(key) + ' ' + formatOption(value[key]));
    return [value['enabled'] ? 'On' : 'Off', ...details].join(' · ');
  }
  if (typeof value === 'number') return String(value);
  return value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
}

// History can include changes to a batch rule without a change to its on/off switch.
export function difference(before: Value | undefined, after: Value | undefined): string {
  if (before && after && typeof before === 'object' && typeof after === 'object') {
    return changedFields(before, after).map(key => {
      return fieldLabel(key) + ' · ' + formatOption(before[key]) + ' → ' + formatOption(after[key]);
    }).join(', ') || display(after);
  }
  return display(before) + ' → ' + display(after);
}

export function groupStandards(settings: Standard[]) {
  const groups: { name: string; rows: Standard[] }[] = [];
  let heading = '';
  for (const [id, info] of Object.entries(catalogue)) {
    if (info.group) heading = info.group;
    const row = settings.find(item => item.id === id);
    if (!row) continue;
    if (groups.at(-1)?.name !== heading) groups.push({ name: heading, rows: [] });
    groups.at(-1)!.rows.push(row);
  }
  return groups;
}
