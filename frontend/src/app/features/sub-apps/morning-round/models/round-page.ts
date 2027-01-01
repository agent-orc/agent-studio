import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { goalHref, teamHref } from '../../../../core/navigation/studio-route';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import type { TaskReferenceStatus } from '../../../../components/task-reference-microcard/task-reference-microcard';
import { laneName, laneTone, type LaneTone } from '../../../../models/lane-presentation';
import type { LiveFigure } from './round-figures';
import type { RoundProject } from './round-project';
import type { RoundAnswer, RoundEntry, RoundMark, RoundObjection, RoundRun, RoundSource, RoundStoredText } from './round-record';
import { DAY_MS, dayText, stampText } from './round-text';

/** The words of a stored text: its placeholders carry the values of the time of writing. */
export function filled(text: string, facts: RoundStoredText['facts']): string {
  return text.replace(/\{f:([^}]+)\}/g, (_, id: string) => facts.find(fact => fact.id === id)?.value ?? '–');
}

/** The local day `yyyy-MM-dd` of a moment on this device. */
export function localDay(at: Date): string {
  const two = (value: number) => String(value).padStart(2, '0');
  return `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())}`;
}

/** Noon keeps the calendar day in every time zone of this device. */
function noon(day: string): Date {
  return new Date(`${day}T12:00:00`);
}

/** The day `count` days before another one. */
export function dayBefore(day: string, count: number): string {
  const at = noon(day);
  at.setDate(at.getDate() - count);
  return localDay(at);
}

/** "Morning round", or "Round of Friday" while the newest round is one of an earlier day. */
export function roundTitle(date: string | null, today: string): string {
  if (!date || date >= today) return 'Morning round';
  const day = noon(date);
  const near = noon(today).getTime() - day.getTime() < 6.5 * DAY_MS;
  return `Round of ${near ? day.toLocaleDateString('en-GB', { weekday: 'long' }) : dayText(day, noon(today))}`;
}

/** When the newest text of the round was written; empty without one. */
export function roundTime(answer: RoundAnswer, now: Date): string {
  const times = answer.members.flatMap(entry => entry.text ? [Date.parse(entry.text.writtenAtUtc)] : []);
  return times.length ? `Written ${stampText(new Date(Math.max(...times)), now)}` : 'No text yet';
}

export function entryOf(answer: RoundAnswer | null, instanceId: string): RoundEntry | null {
  return answer?.members.find(entry => entry.instanceId === instanceId) ?? null;
}

const REASONS: Readonly<Record<string, string>> = {
  'weekly-budget-used-up': 'Weekly budget used up.',
  'over-limit': 'The round exceeded its former budget.',
  'no-host': 'No host could take the session in time.',
  'round-switched-off': 'The morning round was switched off.',
  'round-text-refused': 'The text did not pass the check.',
  'round-objection-refused': 'The objection did not pass the check.',
  'round-time-over': 'The round had to be ready.',
  'response-schema-invalid': 'The answer had the wrong format.',
  'model-call-failed': 'The call to the model failed.',
  'team-member-call-failed': 'The call to the model failed.',
  'team-member-session-timeout': 'The session took too long.',
  'team-member-lease-expired': 'The host did not report a result in time.',
  'member-not-running': 'This member is paused or deactivated.',
};

/** A reason in plain words; one that is a sentence already stays, an unknown code never shows. */
export function reasonText(reason: string | null | undefined): string {
  return REASONS[reason ?? ''] ?? (reason?.includes(' ') ? reason : 'The session ended without a text.');
}

export type RoundRunState =
  | { readonly kind: 'normal' | 'running' }
  | { readonly kind: 'failed'; readonly reason: string; readonly atUtc: string };

/**
 * Whether the member writes at this moment, or could not. A stored text of the day stays when a later run of
 * the same day is open or fails, so the runs say more than the entry; without them the entry decides.
 */
export function runStateOf(entry: RoundEntry | null, runs: readonly RoundRun[], instanceId: string, isToday: boolean): RoundRunState {
  const attempts = runs.flatMap(run => run.members.filter(member => member.instanceId === instanceId).map(member => ({ run, member })));
  const last = attempts[0];
  const open = (state: string) => state === 'waiting' || state === 'running';
  if (last && last.run.finishedAtUtc === null && open(last.member.state)) return { kind: 'running' };
  if (last?.member.state === 'failed' && last.member.finishedAtUtc
    && Date.parse(last.member.finishedAtUtc) > Date.parse(entry?.text?.writtenAtUtc ?? entry?.changedAtUtc ?? '1970-01-01')) {
    return { kind: 'failed', reason: reasonText(last.member.reason), atUtc: last.member.finishedAtUtc };
  }
  // An entry of an earlier day that never ended is no sign of work.
  if (entry?.state === 'running' && isToday) return { kind: 'running' };
  return entry?.state === 'failed' ? { kind: 'failed', reason: reasonText(entry.reason), atUtc: entry.changedAtUtc } : { kind: 'normal' };
}

/** How the newest text of a member was made; null when no listed run wrote it. */
export function madeBy(runs: readonly RoundRun[], instanceId: string): { readonly by: string; readonly tokens: string; readonly skills: readonly string[] } | null {
  for (const run of runs) {
    const member = run.members.find(row => row.instanceId === instanceId && row.state === 'written');
    if (member) {
      return {
        by: run.startedBy.kind === 'person' ? run.startedBy.name : 'the schedule',
        tokens: `${member.tokens.toLocaleString('en-GB')} tokens`, skills: member.skills,
      };
    }
  }
  return null;
}

export const MARKS: Readonly<Record<RoundMark, { readonly label: string; readonly tone: StatusTone }>> = {
  proven: { label: 'Proven', tone: 'success' }, derived: { label: 'Derived', tone: 'info' }, unknown: { label: 'Unknown', tone: 'neutral' },
};

/** The report of a member with its values filled in. */
export interface RoundPageText {
  readonly headline: string;
  readonly parts: readonly { readonly title: string | null; readonly text: string }[];
  readonly mark: RoundMark;
  readonly sources: readonly RoundSource[];
  readonly questions: readonly { readonly question: string; readonly answer: string; readonly mark: RoundMark; readonly sources: readonly RoundSource[] }[];
  readonly writtenAtUtc: string;
}

export function pageText(text: RoundStoredText): RoundPageText {
  const fill = (value: string) => filled(value, text.facts);
  const parts = text.report?.parts;
  return {
    headline: fill(text.report?.title || text.say),
    parts: parts ? [
      { title: 'What happened', text: fill(parts.happened) }, { title: 'Why', text: fill(parts.reason) },
      { title: 'What I do next', text: fill(parts.next) }, { title: 'What I do not know', text: fill(parts.unknown) },
    ] : [text.say, ...text.details].map(line => ({ title: null, text: fill(line) })),
    mark: text.mark, sources: text.sources, writtenAtUtc: text.writtenAtUtc,
    questions: text.questions.map(row => ({ ...row, question: fill(row.question), answer: fill(row.answer) })),
  };
}

/** An objection to the text on the page, with the role and member who wrote it. */
export interface RoundPageObjection { readonly roleId: string; readonly instanceId: string; readonly text: string; readonly sources: readonly RoundSource[] }

/** What the others object to in the text of a member. */
export function objectionsTo(answer: RoundAnswer | null, instanceId: string): readonly RoundPageObjection[] {
  return (answer?.members ?? []).flatMap(({ roleId, instanceId: from, text }) => {
    const objection: RoundObjection | null | undefined = text?.objection;
    return from && objection?.toInstanceId === instanceId
      ? [{ roleId, instanceId: from, text: filled(objection.text, objection.facts ?? []), sources: objection.sources }] : [];
  });
}

/** The words of the facts that are also a live figure; the others are not compared. */
const FACT_WORDS: Readonly<Record<string, string>> = {
  'questions.open': 'Open questions', 'deploys.week': 'Deploys in 7 days', 'deploys.week-failed': 'Failed deploys in 7 days',
  'environments.total': 'Environments', 'environments.running': 'Running environments', 'environments.not-observed': 'Environments not observed',
  'bugs.open': 'Open bugs', 'review.cards': 'Cards that waited for review', 'review.median': 'Median wait for review', 'quota.used': 'Weekly quota used, percent',
};

export interface OldFigure { readonly id: string; readonly words: string; readonly then: string; readonly now: string }

/** The values of a text that are not the live ones any more. */
export function oldFigures(text: RoundStoredText, figure: LiveFigure | null): readonly OldFigure[] {
  return text.facts.flatMap(({ id, value }) => {
    const now = figure?.facts[id];
    return FACT_WORDS[id] && now !== undefined && now !== value ? [{ id, words: FACT_WORDS[id], then: value, now }] : [];
  });
}

export interface SourceLink {
  readonly id: string;
  readonly label: string;
  /** Null for a source without a page. */
  readonly href: string | null;
  readonly lane: { readonly name: string; readonly tone: LaneTone } | null;
}

export interface SourceContext {
  readonly project: RoundProject;
  readonly memberId: string;
  readonly cards: readonly TaskReferenceStatus[];
}

/** The page of a figure by the reference its fact carries. */
function figurePage(ref: string, project: string): readonly [label: string, route: string | null] {
  const [kind, id] = ref.split(':');
  switch (kind) {
    case 'questions': return ['Decisions', '/decisions'];
    case 'decision': return ['Decision', /^DEC-/i.test(id) ? `/decisions/${encodeURIComponent(id)}` : '/decisions'];
    case 'deploys': return ['Deploys', `${project}/deploy`];
    case 'environments': case 'environment': return ['Environments', `${project}/deploy?view=operations`];
    case 'bugs': return ['Open bugs', `${project}/board`];
    case 'review': return ['Cycle time', `${project}/cycle-time`];
    case 'quota': return ['Usage', '/development/usage'];
    case 'round': return ['Round before', null];
    default: return [ref, null];
  }
}

/** The sources of a text as links, each page once; a card also shows its current lane. */
export function sourceLinks(sources: readonly RoundSource[], { project, memberId, cards }: SourceContext): readonly SourceLink[] {
  const hash = window.location.hash;
  const root = `/projects/${encodeURIComponent(project.id)}`;
  const links = sources.map(({ kind, ref }): SourceLink => {
    const link = (label: string, href: string | null): SourceLink => ({ id: `${kind}:${href ?? ref}`, label, href, lane: null });
    switch (kind) {
      case 'card': {
        const lane = cards.find(card => card.key === ref)?.lane;
        return { ...link(ref, withRouteSegment(hash, `/tasks/${encodeURIComponent(ref)}`)), lane: lane ? { name: laneName(lane), tone: laneTone(lane) } : null };
      }
      case 'goal': return link(ref, goalHref({ projectName: project.id, goalKey: ref }, hash));
      case 'deploy': return link('Deploy', withRouteSegment(hash, `${root}/deploy`));
      case 'report': return link('Regular report', teamHref({ kind: 'team', teamMemberId: memberId, workspaceId: project.workspaceId, reportId: ref }, hash));
      default: {
        const [label, route] = figurePage(ref, root);
        return link(label, route && withRouteSegment(hash, route));
      }
    }
  });
  return links.filter((link, index) => links.findIndex(other => other.id === link.id) === index);
}

/** The cards a text names anywhere, so one read fetches all lanes before a question is opened. */
export function cardKeys(text: RoundPageText | null, objections: readonly RoundPageObjection[] = []): readonly string[] {
  const sources = [text, ...text?.questions ?? [], ...objections].flatMap(part => part?.sources ?? []);
  return [...new Set(sources.filter(source => source.kind === 'card').map(source => source.ref))].sort();
}
