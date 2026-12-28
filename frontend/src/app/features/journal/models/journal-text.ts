import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { studioProjectSlug } from '../../../core/navigation/studio-project-slug.util';
import type { IconName } from '../../../models/icon-name';
import type { JournalEntry, JournalFilter, JournalKind, JournalLink } from './journal.model';

export const KINDS: Readonly<Record<JournalKind, { readonly label: string; readonly icon: IconName; readonly tone: StatusTone }>> = {
  changed: { label: 'Changed', icon: 'arrow-up', tone: 'success' },
  learned: { label: 'Learned', icon: 'bar-chart', tone: 'info' },
  waits: { label: 'Waits for a decision', icon: 'hourglass', tone: 'warning' },
};

export const FILTERS: readonly { readonly value: JournalFilter; readonly label: string; readonly testid: string }[] = [
  { value: 'all', label: 'All', testid: 'journal-filter-all' },
  { value: 'changed', label: 'Changed', testid: 'journal-filter-changed' },
  { value: 'learned', label: 'Learned', testid: 'journal-filter-learned' },
  { value: 'waits', label: 'Waits', testid: 'journal-filter-waits' },
];

export const EMPTY_TEXT: Readonly<Record<JournalFilter, string>> = {
  all: 'Nothing here yet. A deploy, a finished improvement check or an open decision shows here.',
  changed: 'No change has reached people yet.',
  learned: 'No improvement check is finished yet.',
  waits: 'No decision waits for you.',
};

/** "Today 11:40", "Yesterday 09:10", "24 Dec 16:05", and the year when it is another one. */
export function whenText(iso: string, now: Date): string {
  const at = new Date(iso);
  const part = (options: Intl.DateTimeFormatOptions) => new Intl.DateTimeFormat('en-GB', options).format(at);
  const midnight = (date: Date) => Date.UTC(date.getFullYear(), date.getMonth(), date.getDate());
  const days = Math.round((midnight(now) - midnight(at)) / 86_400_000);
  const day = days === 0 ? 'Today' : days === 1 ? 'Yesterday'
    : part({ day: 'numeric', month: 'short', ...(at.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' }) });
  return `${day} ${part({ hour: '2-digit', minute: '2-digit' })}`;
}

/** The last line of a row: kind, time and, unless the page shows one project, the project. */
export function metaText(entry: JournalEntry, now: Date, withProject: boolean): string {
  const kind = KINDS[entry.kind].label + (entry.takenBack ? ', then taken back' : '');
  return [kind, whenText(entry.at, now), withProject ? entry.project : null].filter(Boolean).join(' · ');
}

/** The name of the responsible member without the technical prefix of a stored actor. */
export function responsibleText(actor: string | null): string | null {
  return actor?.replace(/^(human|agent|service|operator):/, '') || null;
}

const SOURCES: Readonly<Record<JournalLink['kind'], string>> = {
  card: 'Card', deploy: 'Deploy', milestone: 'Milestone', decision: 'Decision', 'decision-record': 'Decision record',
  dossier: 'Dossier', document: 'Document',
};

export interface SourceLink {
  readonly key: string;
  readonly name: string;
  readonly label: string;
  /** Null for a source without a page on this surface. */
  readonly href: string | null;
}

/** The sources of an entry. The decision itself is not among them: it is the button of the entry. */
export function sourceLinks(entry: JournalEntry, phone: boolean): readonly SourceLink[] {
  return entry.links.filter(link => link.kind !== 'decision').map(link => ({
    key: `${link.kind}:${link.id}`, name: SOURCES[link.kind], label: link.label, href: phone ? phoneHref(entry, link) : studioHref(entry, link),
  }));
}

/** The page where the decision of an entry is answered, or null when the entry asks nothing. */
export function decisionHref(entry: JournalEntry, phone: boolean): string | null {
  const decision = entry.links.find(link => link.kind === 'decision');
  return decision ? phone ? `#/m/decide/${encodeURIComponent(decision.id)}` : '#/decisions' : null;
}

export function cardHref(key: string, phone: boolean): string {
  return `${phone ? '#/m/card' : '#/tasks'}/${encodeURIComponent(key)}`;
}

function studioHref(entry: JournalEntry, { kind, id }: JournalLink): string | null {
  switch (kind) {
    case 'card': return cardHref(id, false);
    case 'deploy': return '#/delivery/history';
    case 'milestone': return entry.project ? `#/progress/${studioProjectSlug(entry.project)}` : '#/progress';
    case 'decision-record': return `#/decisions/${encodeURIComponent(id)}`;
    case 'dossier': return entry.projectId ? `#/projects/${encodeURIComponent(entry.projectId)}/workbenches/${encodeURIComponent(id)}` : null;
    default: return null;
  }
}

/** The phone has a page for one card and keeps the one of a decision record; the other pages have no phone form. */
function phoneHref(entry: JournalEntry, link: JournalLink): string | null {
  if (link.kind === 'card') return cardHref(link.id, true);
  if (link.kind === 'decision-record') return studioHref(entry, link);
  return link.kind === 'dossier' && entry.projectId
    ? `#/m/read/${encodeURIComponent(entry.projectId)}/${encodeURIComponent(link.id)}` : null;
}

export interface JournalSection {
  readonly id: 'new' | 'earlier' | 'all';
  /** Null for a list without the line. */
  readonly title: string | null;
  readonly entries: readonly JournalEntry[];
}

/** The entries newer than the last visit under the line "New since your last visit", and the others below. */
export function journalSections(entries: readonly JournalEntry[], since: string | null): readonly JournalSection[] {
  const limit = since === null ? Infinity : Date.parse(since);
  const fresh = entries.filter(entry => Date.parse(entry.at) > limit);
  if (fresh.length === 0) return entries.length ? [{ id: 'all', title: null, entries }] : [];
  const earlier = entries.filter(entry => Date.parse(entry.at) <= limit);
  return [
    { id: 'new', title: 'New since your last visit', entries: fresh },
    ...(earlier.length ? [{ id: 'earlier' as const, title: 'Earlier', entries: earlier }] : []),
  ];
}
