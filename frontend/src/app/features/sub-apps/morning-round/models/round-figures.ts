import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { cliLabel } from '../../../../components/task-live-status/task-live-status.util';
import type { RoundProject } from './round-project';
import { DAY_MS, amountOfTime, counted, inSentence, momentText, waitText, weekdayTime } from './round-text';

export type FigureId = 'questions' | 'deploys' | 'environments' | 'bugs' | 'review' | 'quota';

/** One entry behind a figure: a card, a run, an environment or a subscription. */
interface FigureRow {
  readonly id: string;
  readonly label: string;
  /** Studio route of the entry; null when it has no page. */
  readonly route: string | null;
  readonly text: string;
  readonly meta: string;
  readonly state: { readonly label: string; readonly tone: StatusTone } | null;
}

/** One key figure, read live from Studio. */
export interface RoundFigure {
  readonly value: string;
  readonly unit: string;
  readonly note: string;
  readonly tone: 'plain' | 'warning' | 'danger';
  /** Heading of `rows` on the member page. */
  readonly rowsTitle: string;
  /** At most `MAX_ROWS` entries. */
  readonly rows: readonly FigureRow[];
  readonly more: { readonly label: string; readonly route: string };
}

export const MAX_ROWS = 6;

function cardRoute(key: string): string {
  return `/tasks/${encodeURIComponent(key)}`;
}

function projectRoute(project: RoundProject, page: string): string {
  return `/projects/${encodeURIComponent(project.id)}/${page}`;
}

/** The fields read from `GET /api/operator/attention/brief`. */
export interface AttentionAnswer {
  readonly items: readonly {
    readonly occurrenceId: string;
    readonly subjectKind: string;
    readonly subjectKey: string;
    readonly group: string;
    readonly title: string;
    readonly waitingSince: string;
    readonly project?: string;
    readonly cardKey?: string;
  }[];
  readonly unread?: number;
}

type AttentionItem = AttentionAnswer['items'][number];

function questionRoute(item: AttentionItem): string {
  if (item.subjectKind === 'card') return cardRoute(item.cardKey ?? item.subjectKey);
  return item.subjectKind === 'record' ? `/decisions/${encodeURIComponent(item.subjectKey)}` : '/decisions';
}

export function questionsFigure(answer: AttentionAnswer, project: RoundProject, nowMs: number): RoundFigure {
  const items = answer.items.filter(item => item.group === 'questions' && item.project === project.id)
    .sort((a, b) => Date.parse(a.waitingSince) - Date.parse(b.waitingSince));
  const unread = answer.unread ?? 0;
  const oldest = items.length ? nowMs - Date.parse(items[0].waitingSince) : 0;
  return {
    value: String(items.length), unit: items.length === 1 ? 'question' : 'questions',
    // The server counts what it could not read over all projects, so the figure may be too low.
    note: unread ? `${counted(unread, 'source', 'sources')} could not be read` : items.length ? `oldest ${waitText(oldest)}` : 'nothing waits',
    tone: unread || oldest > DAY_MS ? 'warning' : 'plain',
    rowsTitle: 'Questions that wait for you',
    rows: items.slice(0, MAX_ROWS).map(item => ({
      id: item.occurrenceId, label: item.cardKey ?? (item.subjectKind === 'record' ? item.subjectKey : 'Question'),
      route: questionRoute(item), text: item.title, meta: waitText(nowMs - Date.parse(item.waitingSince)), state: null,
    })),
    more: { label: 'Open Decisions', route: '/decisions' },
  };
}

/** The fields read from `GET /api/projects/{p}/deploy/deployments/page`. */
export interface DeployRunPage {
  readonly items: readonly {
    readonly id: string;
    readonly environmentId: string;
    readonly trigger: string;
    readonly createdAtUtc: string;
    readonly finishedAtUtc?: string | null;
  }[];
  readonly total: number;
}

const TRIGGERS: Readonly<Record<string, string>> = {
  deploy: 'Deploy', redeploy: 'Repeated deploy', rollback: 'Rollback', 'automatic-rollback': 'Automatic rollback',
};

/** Finished runs only: a run that still waits for an approval or was cancelled is no deploy. */
export function deploysFigure(succeeded: DeployRunPage, failed: DeployRunPage, project: RoundProject, nowMs: number): RoundFigure {
  const runs = [
    ...succeeded.items.map(run => ({ run, state: { label: 'Succeeded', tone: 'success' as StatusTone } })),
    ...failed.items.map(run => ({ run, state: { label: 'Failed', tone: 'danger' as StatusTone } })),
  ].map(({ run, state }) => ({ run, state, at: Date.parse(run.finishedAtUtc ?? run.createdAtUtc) })).sort((a, b) => b.at - a.at);
  const total = succeeded.total + failed.total;
  return {
    value: String(total), unit: '', note: failed.total ? `${failed.total} failed` : total ? 'none failed' : 'no deploy finished', tone: 'plain',
    rowsTitle: 'Latest deploys',
    rows: runs.slice(0, MAX_ROWS).map(({ run, state, at }) => ({
      id: run.id, label: TRIGGERS[run.trigger] ?? run.trigger, route: projectRoute(project, 'deploy'),
      text: run.environmentId, meta: momentText(new Date(at), new Date(nowMs)), state,
    })),
    more: { label: 'Open Deploy', route: projectRoute(project, 'deploy') },
  };
}

/** The fields read from `GET /api/projects/{p}/deploy/operations`. */
export interface OperationsAnswer {
  readonly environments: readonly {
    readonly environment: { readonly id: string; readonly name: string };
    readonly observed?: { readonly state: string } | null;
    readonly runtimeIncident?: { readonly kind: string; readonly endedAt?: string | null } | null;
  }[];
}

function hostState(row: OperationsAnswer['environments'][number]): { state: string; label: string; tone: StatusTone } {
  const state = row.runtimeIncident && !row.runtimeIncident.endedAt ? row.runtimeIncident.kind : row.observed?.state ?? 'unknown';
  const words = state.replace(/-/g, ' ');
  return {
    state, label: state === 'unknown' ? 'Not observed' : words.charAt(0).toUpperCase() + words.slice(1),
    tone: state === 'running' ? 'success' : state === 'starting' ? 'running' : state === 'unknown' ? 'neutral' : 'danger',
  };
}

export function environmentsFigure(answer: OperationsAnswer, project: RoundProject): RoundFigure {
  const rows = answer.environments.map(row => ({ environment: row.environment, ...hostState(row) }));
  const running = rows.filter(row => row.state === 'running').length;
  const unobserved = rows.filter(row => row.state === 'unknown').length;
  const problem = rows.find(row => row.tone === 'danger') ?? rows.find(row => row.state === 'starting');
  const route = projectRoute(project, 'deploy?view=operations');
  return {
    // Without a single observation there is nothing to count: "0 of 3" would say that all are down.
    value: rows.length === 0 ? '0' : unobserved === rows.length ? 'Not observed' : `${running} of ${rows.length}`,
    unit: '',
    note: rows.length === 0 ? 'no environment declared' : problem ? `${problem.environment.name}: ${problem.label.toLowerCase()}`
      : unobserved === rows.length ? counted(rows.length, 'environment', 'environments')
        : unobserved ? `${unobserved} not observed` : 'all running',
    tone: problem?.tone === 'danger' ? 'danger' : 'plain',
    rowsTitle: 'Environments',
    rows: rows.slice(0, MAX_ROWS).map(row => ({
      id: row.environment.id, label: row.environment.name, route, text: '', meta: '', state: { label: row.label, tone: row.tone },
    })),
    more: { label: 'Open Operations', route },
  };
}

/** The fields read from `GET /api/projects/{p}/bugs?from&to`, one entry per day. */
export interface BugsAnswer {
  readonly days: readonly {
    readonly openBugCards: { readonly count: number; readonly references: readonly string[] };
    readonly bugCardsOpened: { readonly references: readonly string[] };
  }[];
}

export function bugsFigure(answer: BugsAnswer, project: RoundProject): RoundFigure {
  const today = answer.days[answer.days.length - 1].openBugCards;
  const change = today.count - answer.days[0].openBugCards.count;
  const recent = new Set(answer.days.flatMap(day => day.bugCardsOpened.references));
  const keys = [...today.references].sort((a, b) => Number(recent.has(b)) - Number(recent.has(a)));
  return {
    value: String(today.count), unit: '',
    note: change === 0 ? 'as many as a week ago' : `${Math.abs(change)} ${change > 0 ? 'more' : 'fewer'} than a week ago`,
    tone: change > 0 ? 'danger' : 'plain',
    rowsTitle: 'Open bugs, new ones first',
    rows: keys.slice(0, MAX_ROWS).map(key => ({
      id: key, label: key, route: cardRoute(key), text: recent.has(key) ? 'Reported in the last 7 days' : 'Older than 7 days', meta: '', state: null,
    })),
    more: { label: 'Open the board', route: projectRoute(project, 'board') },
  };
}

/** The fields read from `GET /api/projects/{p}/cycle-time?window=7d`. */
export interface CycleTimeAnswer {
  readonly aggregates: readonly { readonly stage: string; readonly count: number; readonly p50: number | null }[];
  readonly tasks: readonly {
    readonly taskKey: string;
    readonly title: string;
    readonly stages: { readonly reviewWait: number } | null;
  }[];
}

/** The stage between the end of coding and the start of the review; its values are seconds. */
const REVIEW_STAGE = 'reviewWait';

export function reviewFigure(answer: CycleTimeAnswer, project: RoundProject): RoundFigure {
  const stage = answer.aggregates.find(row => row.stage === REVIEW_STAGE);
  if (!stage) throw new Error(`The cycle time has no stage ${REVIEW_STAGE}.`);
  const median = stage.p50 === null ? null : amountOfTime(stage.p50 * 1000);
  const tasks = answer.tasks.filter(task => (task.stages?.reviewWait ?? 0) > 0)
    .sort((a, b) => b.stages!.reviewWait - a.stages!.reviewWait);
  return {
    value: median?.value ?? 'None', unit: median?.unit ?? '',
    note: median ? `median of ${counted(stage.count, 'card', 'cards')}, 7 days` : 'no card waited in 7 days', tone: 'plain',
    rowsTitle: 'Longest waits, finished cards of 7 days',
    rows: tasks.slice(0, MAX_ROWS).map(task => {
      const wait = amountOfTime(task.stages!.reviewWait * 1000);
      return { id: task.taskKey, label: task.taskKey, route: cardRoute(task.taskKey), text: task.title, meta: `${wait.value} ${wait.unit}`, state: null };
    }),
    more: { label: 'Open Cycle time', route: projectRoute(project, 'cycle-time') },
  };
}

/** The fields read from `GET /api/usage/cockpit`. */
export interface QuotaAnswer {
  readonly clis: readonly {
    readonly cliId: string;
    readonly subscriptionKey?: string | null;
    readonly fetchedAt: string | null;
    readonly ttlSeconds: number;
    readonly suspicious: boolean;
    readonly probeFailedAt?: string | null;
    readonly windows: readonly {
      readonly label: string;
      readonly usedPct: number | null;
      readonly resetAtUtc: string | null;
      readonly suspiciousReason: string | null;
    }[];
  }[];
}

type Subscription = QuotaAnswer['clis'][number];

/** The warning step of the usage footer. */
const QUOTA_WARNING_PCT = 80;

/** The week over all models, as in the usage footer; the buckets of single models do not count. */
function weekOf(subscription: Subscription) {
  const weeks = subscription.windows.filter(window => /week/i.test(window.label) && !/spark|fable/i.test(window.label));
  return weeks.find(window => /all/i.test(window.label)) ?? weeks[0];
}

function outdated(subscription: Subscription, nowMs: number): boolean {
  return !!subscription.probeFailedAt || nowMs - Date.parse(subscription.fetchedAt ?? '') > subscription.ttlSeconds * 1000;
}

/** The quota belongs to the subscriptions, not to one project; the figure is the one that is used most. */
export function quotaFigure(answer: QuotaAnswer, nowMs: number): RoundFigure {
  const rows = answer.clis.flatMap(cli => {
    const week = weekOf(cli);
    if (week?.usedPct == null || cli.suspicious || week.suspiciousReason) return [];
    // An older reading stays useful as long as it says when it was taken.
    const when = cli.fetchedAt && outdated(cli, nowMs) ? `as of ${inSentence(momentText(new Date(cli.fetchedAt), new Date(nowMs)))}`
      : week.resetAtUtc ? `resets ${weekdayTime(new Date(week.resetAtUtc))}` : '';
    return [{ id: `${cli.cliId}/${cli.subscriptionKey ?? ''}`, name: cliLabel(cli.cliId), used: Math.round(week.usedPct), when }];
  }).sort((a, b) => b.used - a.used);
  if (!rows.length) throw new Error('No subscription reports a weekly quota.');
  const [top] = rows;
  return {
    value: String(top.used), unit: '%', note: [rows.length > 1 ? top.name : '', top.when].filter(Boolean).join(', '),
    tone: top.used > QUOTA_WARNING_PCT ? 'warning' : 'plain',
    rowsTitle: 'Subscriptions, this week',
    rows: rows.slice(0, MAX_ROWS).map(row => ({
      id: row.id, label: row.name, route: '/development/usage', text: `${row.used} % used`, meta: row.when, state: null,
    })),
    more: { label: 'Open Usage', route: '/development/usage' },
  };
}
