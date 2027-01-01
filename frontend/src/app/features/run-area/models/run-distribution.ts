import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/**
 * Quota distribution wire shapes (AGT-5243 to AGT-5246) and the pure view
 * mapping of the Operations Distribution view (AGT-5248). Contract:
 * docs/system/contracts/model-selection-api.md, "Distribution rounds and the
 * mode switch".
 */

export const DISTRIBUTION_MODES = ['off', 'shadow', 'rules', 'team'] as const;
export type DistributionMode = typeof DISTRIBUTION_MODES[number];

/** `GET /api/model-selection/policy/quota-distribution`. */
export interface DistributionModeState {
  readonly mode: string;
  readonly canChange: boolean;
}

/** One provider window of `GET /api/cli/quota/outlook`. */
export interface QuotaOutlookWindow {
  readonly cliType: string;
  readonly subscriptionKey: string | null;
  readonly windowLabel: string;
  readonly usedPct: number | null;
  readonly resetAt: string | null;
  readonly hoursToReset: number | null;
  readonly capPct: number;
  readonly codingCapPct: number;
  readonly unusedAtResetPoints: number | null;
  readonly evidence: string;
}

export interface SelectionRoute {
  readonly cliType: string;
  readonly model: string | null;
  readonly thinkingLevel: string | null;
}

/** An active card move of `GET /api/quota-distribution/active`. */
export interface CardMove {
  readonly id: string;
  readonly cardKey: string;
  readonly project: string;
  readonly targetCli: string;
  readonly model: string;
  readonly thinkingLevel: string;
  readonly until: string;
  readonly endsAtUsedPct: number | null;
  readonly roundId: string;
  readonly decisionRecordId: string;
  readonly reason: string;
  readonly setBy: string;
  readonly setAt: string;
  readonly from: SelectionRoute;
}

/** A review step move of `GET /api/quota-distribution/step-moves`, which also lists ended ones. */
export interface StepMove {
  readonly id: string;
  readonly project: string;
  readonly pipelineType: string;
  readonly stepId: string;
  /** Null, like `from`, in a record written before AGT-5440. */
  readonly stepName: string | null;
  readonly from: SelectionRoute | null;
  readonly targetCli: string;
  readonly model: string;
  readonly thinkingLevel: string;
  readonly until: string;
  readonly status: string;
}

interface DistributionWindowState {
  readonly cliType: string;
  readonly subscriptionKey: string | null;
  readonly windowLabel: string;
  readonly state: string;
}

interface DistributionRoundMove {
  readonly action: { readonly kind: string; readonly subject: string };
  readonly project: string | null;
  readonly moveId: string | null;
  readonly result: string | null;
  readonly undo: string | null;
}

/** One round of `GET /api/quota-distribution/rounds`, newest first. */
export interface DistributionRound {
  readonly id: string;
  readonly at: string;
  readonly trigger: string;
  readonly mode: string;
  readonly status: string;
  readonly chooser: string;
  readonly windows: readonly DistributionWindowState[];
  readonly refusedCandidates: readonly unknown[];
  readonly chosenMoves: readonly DistributionRoundMove[];
  readonly skipReason: string | null;
  readonly repeats: number;
  readonly decisionRecordId: string | null;
  readonly applied: boolean;
}

export interface WindowRow {
  readonly key: string;
  readonly provider: string;
  readonly account: string | null;
  readonly window: string;
  readonly usedPct: number | null;
  readonly capPct: number;
  readonly resetAt: string | null;
  readonly hoursLeft: number | null;
  readonly state: string;
  readonly unusedAtReset: number | null;
}

export interface RoundRow {
  readonly id: string;
  readonly at: string;
  readonly trigger: string;
  readonly mode: string;
  readonly status: string;
  readonly chosen: number;
  readonly applied: number;
  readonly refused: number;
  readonly detail: string | null;
  readonly decisionRecordId: string | null;
  readonly undoable: boolean;
}

const MODE_DESCRIPTIONS: Readonly<Record<DistributionMode, string>> = {
  off: 'No rounds run.',
  shadow: 'Rounds record their decision and apply nothing.',
  rules: 'Rounds apply the rule plan.',
  team: 'Rounds apply the moves the Quota steward chooses within the allowed moves.',
};

/** Window states of `QuotaDistributionPolicy`; `not-evaluated` means no round read the window yet. */
const STATE_LABELS: Readonly<Record<string, string>> = {
  normal: 'Normal',
  'near-limit': 'Near limit',
  blocked: 'Blocked',
  'use-before-reset': 'Use before reset',
  unknown: 'Unknown',
  'not-evaluated': 'Not evaluated',
};

const STATE_TONES: Readonly<Record<string, StatusTone>> = {
  normal: 'success',
  'near-limit': 'warning',
  blocked: 'danger',
  'use-before-reset': 'info',
};

const ROUND_TONES: Readonly<Record<string, StatusTone>> = {
  applied: 'success',
  applying: 'running',
  recording: 'running',
  recorded: 'info',
  undone: 'neutral',
  skipped: 'neutral',
};

const PROVIDER_LABELS: Readonly<Record<string, string>> = { claude: 'Claude', codex: 'Codex', gemini: 'Gemini', copilot: 'Copilot' };

export function isDistributionMode(value: string): value is DistributionMode {
  return (DISTRIBUTION_MODES as readonly string[]).includes(value);
}

export function modeLabel(mode: string): string {
  return isDistributionMode(mode) ? mode[0].toUpperCase() + mode.slice(1) : mode;
}

export function modeDescription(mode: string): string {
  return isDistributionMode(mode) ? MODE_DESCRIPTIONS[mode] : 'Unknown mode; the backend treats it as off.';
}

function providerLabel(cli: string): string {
  return PROVIDER_LABELS[cli.toLowerCase()] ?? cli;
}

export function windowStateLabel(state: string): string {
  return STATE_LABELS[state] ?? state;
}

export function windowStateTone(state: string): StatusTone {
  return STATE_TONES[state] ?? 'neutral';
}

export function roundStatusLabel(status: string): string {
  return status ? status[0].toUpperCase() + status.slice(1) : status;
}

export function roundStatusTone(status: string): StatusTone {
  return ROUND_TONES[status] ?? 'neutral';
}

/** `cli/model/thinking`, the form the timeline events also use. */
export function describeRoute(route: SelectionRoute): string {
  return [route.cliType, route.model, route.thinkingLevel].filter(Boolean).join('/');
}

export function stepLabel(move: StepMove): string {
  return move.stepName || move.stepId;
}

/** The active step moves, soonest end first. */
export function activeStepMoves(moves: readonly StepMove[]): StepMove[] {
  return moves.filter(move => move.status === 'active').sort((a, b) => a.until.localeCompare(b.until)
    || a.project.localeCompare(b.project) || stepLabel(a).localeCompare(stepLabel(b)));
}

export function moveTarget(move: Pick<CardMove, 'targetCli' | 'model' | 'thinkingLevel'>): string {
  return describeRoute({ cliType: move.targetCli, model: move.model, thinkingLevel: move.thinkingLevel });
}

function sameWindow(a: { cliType: string; subscriptionKey: string | null; windowLabel: string },
  b: { cliType: string; subscriptionKey: string | null; windowLabel: string }): boolean {
  return a.cliType.toLowerCase() === b.cliType.toLowerCase()
    && (a.subscriptionKey ?? null) === (b.subscriptionKey ?? null)
    && a.windowLabel.toLowerCase() === b.windowLabel.toLowerCase();
}

/**
 * One row per outlook window. The state is the one the newest round that read
 * the window gave it; the outlook itself carries no distribution state.
 */
export function windowRows(outlook: readonly QuotaOutlookWindow[], rounds: readonly DistributionRound[]): WindowRow[] {
  return outlook.map(window => {
    const state = rounds.flatMap(round => round.windows ?? []).find(candidate => sameWindow(candidate, window))?.state;
    return {
      key: `${window.cliType}|${window.subscriptionKey ?? ''}|${window.windowLabel}`,
      provider: providerLabel(window.cliType),
      account: window.subscriptionKey,
      window: window.windowLabel,
      usedPct: window.usedPct,
      capPct: window.capPct,
      resetAt: window.resetAt,
      hoursLeft: window.hoursToReset,
      state: state ?? 'not-evaluated',
      unusedAtReset: window.unusedAtResetPoints,
    };
  });
}

export function roundRows(rounds: readonly DistributionRound[]): RoundRow[] {
  return rounds.map(round => {
    const chosen = round.chosenMoves ?? [];
    return {
      id: round.id,
      at: round.at,
      trigger: round.trigger,
      mode: round.mode,
      status: round.status,
      chosen: chosen.length,
      applied: chosen.filter(move => move.result === 'applied').length,
      refused: round.refusedCandidates?.length ?? 0,
      detail: round.status === 'skipped' && round.skipReason
        ? `${round.skipReason}${round.repeats > 0 ? ` · repeated ${round.repeats} times` : ''}`
        : null,
      decisionRecordId: round.decisionRecordId,
      undoable: round.status === 'applied' && round.applied,
    };
  });
}

/** Hours with one decimal below ten, whole hours above. */
export function formatHours(hours: number | null): string {
  if (hours == null || !Number.isFinite(hours)) return '—';
  if (hours < 0) return '0 h';
  return `${hours < 10 ? hours.toFixed(1) : Math.round(hours)} h`;
}

export function formatPct(value: number | null): string {
  return value == null || !Number.isFinite(value) ? '—' : `${Math.round(value)} %`;
}

export function formatPoints(value: number | null): string {
  return value == null || !Number.isFinite(value) ? '—' : `${Math.round(value)} pts`;
}
