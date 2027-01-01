import { confirmationLevelLabel, type OperatorConfirmationLevel } from './operator-approval.model';
import type { OperatorTier } from './standing-grant.model';

/**
 * Wire types and presentation of the Owner's confirmation levels (AGT-4747,
 * page AGT-4748): `GET /api/auth/iam/operator-confirmation-levels` lists every
 * level-gated operation; `PUT` on the same path saves several changes with one
 * fresh second factor.
 */

export interface OperatorConfirmationLevelView {
  operation: string;
  title: string;
  tier: OperatorTier;
  level: OperatorConfirmationLevel;
  defaultLevel: OperatorConfirmationLevel;
  changeable: boolean;
  floor: OperatorConfirmationLevel;
  refusedToOperatorSessions: boolean;
  changedAt: string | null;
  changedBy: string | null;
}

export interface ConfirmationLevelChange {
  operation: string;
  level: OperatorConfirmationLevel;
}

export type ConfirmationGroupKey = 'cards' | 'deploy-hosts' | 'gates' | 'models-routing' | 'access-secrets' | 'other';

export interface ConfirmationGroup {
  key: ConfirmationGroupKey;
  title: string;
  rows: OperatorConfirmationLevelView[];
}

const GROUP_TITLES: Record<ConfirmationGroupKey, string> = {
  cards: 'Cards',
  'deploy-hosts': 'Deploy and hosts',
  gates: 'Gates',
  'models-routing': 'Models and routing',
  'access-secrets': 'Access, secrets and data',
  other: 'Other operations',
};

const GROUP_ORDER: readonly ConfirmationGroupKey[] = ['cards', 'deploy-hosts', 'gates', 'models-routing', 'access-secrets', 'other'];

interface OperationText { group: ConfirmationGroupKey; label: string; explanation: string }

/** Plain-language label and one line per catalogued operation; an operation missing here keeps its catalogue title. */
const OPERATIONS: Readonly<Record<string, OperationText>> = {
  observe: { group: 'cards', label: 'Read the board', explanation: 'Read cards, runs, logs, metrics, host status and audit.' },
  'card.requeue': { group: 'cards', label: 'Requeue a card', explanation: 'Move a card back into a queue lane ahead of its run.' },
  'card.steer': { group: 'cards', label: 'Steer a run', explanation: 'Send a follow-up instruction to a card\'s run.' },
  'card.attention': { group: 'cards', label: 'Hold a card', explanation: 'Take a card\'s attention so the board leaves it alone meanwhile.' },
  'card.archive': { group: 'cards', label: 'Archive a card', explanation: 'Archive a card that discards no unintegrated work, with a written reason.' },
  'card.accept': { group: 'cards', label: 'Accept a card', explanation: 'Accept a reviewed card whose review verdict and integration are green.' },
  'card.accept-override': { group: 'cards', label: 'Accept with an override', explanation: 'Accept a card without green evidence, with a written reason.' },
  'card.archive-override': { group: 'cards', label: 'Archive with an override', explanation: 'Archive a card whose delivery is not integrated yet, with a written reason.' },
  'attention.dismiss': { group: 'cards', label: 'Dismiss attention items', explanation: 'Close open operator attention items.' },
  'operator-log.append': { group: 'cards', label: 'Write the operator log', explanation: 'Add an entry to a project\'s operator log.' },
  'goal.change': { group: 'cards', label: 'Change a goal', explanation: 'Create or edit a goal, move its state, or link Dossiers to goals. Rank, hard limits and thresholds stay with the Owner.' },
  'host.inspect': { group: 'deploy-hosts', label: 'Inspect a host', explanation: 'Read a host\'s status and health.' },
  'host.logs.collect': { group: 'deploy-hosts', label: 'Collect host logs', explanation: 'Collect the allowlisted logs of a host.' },
  'operator-artifact.retry': { group: 'deploy-hosts', label: 'Retry an artifact', explanation: 'Ask a host to retry one exact artifact.' },
  'service.restart': { group: 'deploy-hosts', label: 'Restart a service', explanation: 'Restart an allowlisted service on a host.' },
  'host.drain': { group: 'deploy-hosts', label: 'Drain a host', explanation: 'Let running work finish and give the host no new work.' },
  'host.resume': { group: 'deploy-hosts', label: 'Resume a host', explanation: 'Give a drained host new work again.' },
  'host.configuration.apply': { group: 'deploy-hosts', label: 'Apply host configuration', explanation: 'Apply a reviewed configuration file on a host.' },
  'host.certificate.issue': { group: 'deploy-hosts', label: 'Issue a host certificate', explanation: 'Issue a short-lived certificate for a host.' },
  'host.certificate.revoke': { group: 'deploy-hosts', label: 'Revoke a host certificate', explanation: 'Revoke a host certificate so it stops working.' },
  'host.enrollment': { group: 'deploy-hosts', label: 'Enroll or remove a host', explanation: 'Add a host to Studio or remove one.' },
  'runner-capacity-trial': { group: 'deploy-hosts', label: 'Runner capacity trial', explanation: 'Try a different number of parallel runs on a runner.' },
  'tool-use.read': { group: 'other', label: 'Read tool-use metrics', explanation: 'Inspect weekly figures and bounded call sequences.' },
  'deploy.record': { group: 'deploy-hosts', label: 'Record deploy', explanation: 'Document a deploy attempt and its outcome.' },
  'stage.deploy': { group: 'deploy-hosts', label: 'Deploy to stage', explanation: 'Deploy a commit with full gate evidence to stage.' },
  'production.promote': { group: 'deploy-hosts', label: 'Promote to production', explanation: 'Promote a commit with full gate evidence to production.' },
  'deploy.blocker-override': { group: 'deploy-hosts', label: 'Override a deploy blocker', explanation: 'Deploy or restart although a preflight check blocks it.' },
  'gate.rerun': { group: 'gates', label: 'Re-run a gate', explanation: 'Run a card\'s gate checks again.' },
  'gate.bypass': { group: 'gates', label: 'Bypass a gate', explanation: 'Deliver a card without passing its gate.' },
  'post-merge.stop-lift': { group: 'gates', label: 'Lift a develop stop', explanation: 'Let merges continue after a stop caused by an environment fault.' },
  'project.testing.set': { group: 'gates', label: 'Set the testing strategy', explanation: 'Change which tests a project\'s gate runs.' },
  'project.route-request.preview': { group: 'models-routing', label: 'Preview a routing change', explanation: 'Show what a model or route change would do, without applying it.' },
  'project.route-request.apply': { group: 'models-routing', label: 'Apply a routing change', explanation: 'Change which model or route a project\'s steps use.' },
  'secrets.change': { group: 'access-secrets', label: 'Change secrets', explanation: 'Add, change or remove a project or environment secret.' },
  'keys.rotate': { group: 'access-secrets', label: 'Rotate keys', explanation: 'Replace runner, telemetry or signing keys.' },
  'access.change': { group: 'access-secrets', label: 'Change access', explanation: 'Add people, tokens or role bindings.' },
  'grant.change': { group: 'access-secrets', label: 'Change standing grants', explanation: 'Grant or end routine authority for an operator agent.' },
  'catalogue.change': { group: 'access-secrets', label: 'Change confirmation levels', explanation: 'Change the operation catalogue and the levels on this page.' },
  'exposure.change': { group: 'access-secrets', label: 'Change exposure', explanation: 'Change firewall rules or what a project exposes to the network.' },
  'data.delete': { group: 'access-secrets', label: 'Delete data', explanation: 'Delete cards, files or project data for good.' },
  'history.rewrite': { group: 'access-secrets', label: 'Rewrite history', explanation: 'Force push or rewrite a branch\'s history.' },
};

export const CONFIRMATION_LEVELS: readonly OperatorConfirmationLevel[] = ['free', 'click', 'second-factor'];

/** What each level asks of the Owner, in one line. */
export const LEVEL_MEANINGS: Record<OperatorConfirmationLevel, string> = {
  free: 'Runs at once and is audited.',
  click: 'Waits for your click in Studio.',
  'second-factor': 'Waits for your confirmation with a second factor.',
};

const RANK: Record<OperatorConfirmationLevel, number> = { free: 0, click: 1, 'second-factor': 2 };

export function levelRank(level: OperatorConfirmationLevel): number {
  return RANK[level] ?? RANK['second-factor'];
}

export function operationLabel(view: Pick<OperatorConfirmationLevelView, 'operation' | 'title'>): string {
  return OPERATIONS[view.operation]?.label ?? view.title;
}

export function operationExplanation(view: Pick<OperatorConfirmationLevelView, 'operation' | 'title'>): string {
  return OPERATIONS[view.operation]?.explanation ?? view.title;
}

/** The rows in the page's groups, in catalogue order inside each group; empty groups are left out. */
export function groupConfirmationLevels(views: readonly OperatorConfirmationLevelView[]): ConfirmationGroup[] {
  const groups = new Map<ConfirmationGroupKey, OperatorConfirmationLevelView[]>();
  for (const view of views) {
    const key = OPERATIONS[view.operation]?.group ?? 'other';
    groups.set(key, [...(groups.get(key) ?? []), view]);
  }
  return GROUP_ORDER.filter(key => groups.has(key)).map(key => ({ key, title: GROUP_TITLES[key], rows: groups.get(key)! }));
}

/** Why the whole switch of a row cannot be changed, or `null` when it can. */
export function fixedReason(view: OperatorConfirmationLevelView): string | null {
  if (view.changeable) return null;
  const level = confirmationLevelLabel(view.defaultLevel);
  return view.operation === 'observe'
    ? `Fixed at ${level}: reading is never asked.`
    : `Fixed at ${level}: access, grants and these levels always need your second factor.`;
}

/** Why one level of a row cannot be chosen, or `null` when it can. */
export function optionReason(view: OperatorConfirmationLevelView, level: OperatorConfirmationLevel): string | null {
  const fixed = fixedReason(view);
  if (fixed) return fixed;
  return levelRank(level) < levelRank(view.floor)
    ? `At least ${confirmationLevelLabel(view.floor)}: this runs only on your decision of the exact request.`
    : null;
}

/** The changes a draft makes against the saved levels, in catalogue order; a draft equal to the saved level is no change. */
export function pendingLevelChanges(views: readonly OperatorConfirmationLevelView[],
  draft: Readonly<Record<string, OperatorConfirmationLevel>>): ConfirmationLevelChange[] {
  return views.filter(view => draft[view.operation] !== undefined && draft[view.operation] !== view.level)
    .map(view => ({ operation: view.operation, level: draft[view.operation] }));
}

/** The last changes, newest first: who set which operation to which level, and when. */
export function recentLevelChanges(views: readonly OperatorConfirmationLevelView[], limit = 8): OperatorConfirmationLevelView[] {
  return views.filter(view => !!view.changedAt)
    .sort((left, right) => (right.changedAt ?? '').localeCompare(left.changedAt ?? ''))
    .slice(0, limit);
}
