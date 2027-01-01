import type { WorkbenchBriefDocument } from '../../../../../models/project-docs.model';
import type { ReleasePageListItem } from '../../../../release-pages';
import type { ReadingMark } from '../state/reading-memory.store';
import { firstSentence, plainText } from './reading-text';

/** One line of the Read page: a document, a release page or a report of a team member. */
export interface ReadingItem {
  /** Address below `#/m/read`; joined by `/` it also names the item in the reading memory. */
  readonly path: readonly string[];
  readonly source: 'document' | 'release' | 'report';
  readonly title: string;
  readonly sentence: string;
  /** The project, or "Report". */
  readonly place: string;
  readonly minutes: number;
  readonly questions: number;
  readonly updatedAt: string;
  /** False for a history document; the list shows it only in the search. */
  readonly current: boolean;
  readonly kind: string | null;
  readonly project: { readonly id: string; readonly name: string } | null;
  readonly document: { readonly id: string; readonly key: string | null } | null;
}

/** A published report as `GET /api/workspaces/{id}/team-members/reports` answers it. */
export interface PublishedReport {
  readonly id: string;
  readonly teamMemberId: string;
  readonly instanceId?: string;
  readonly publishedAtUtc: string;
  readonly state: string;
  readonly statusReason?: string;
  readonly figures?: readonly { readonly name: string; readonly value: number; readonly unit: string }[];
  readonly openItems: readonly { readonly itemId: string; readonly title: string; readonly body?: string | null }[];
}

export const RELEASE_PATH = 'releases';
export const REPORT_PATH = 'reports';
const DAY_MS = 86_400_000;
const NEW_DAYS = 7;
/** A project that releases many times a day must not push the documents out of "New"; the search finds the others. */
const NEW_RELEASES_PER_PROJECT = 3;
const WORDS_PER_MINUTE = 200;
const SEARCH_LIMIT = 50;
/** Below this the person only opened the document; above {@link READ_TO_END} they read it. */
const STARTED = 0.02;
export const READ_TO_END = 0.97;

const KIND_SECTIONS: Readonly<Record<string, string>> = {
  concept: 'Concepts', plan: 'Plans', decision: 'Decisions', research: 'Research', guide: 'Guides', story: 'Stories',
};

export function readingKey(item: Pick<ReadingItem, 'path'>): string {
  return item.path.join('/');
}

export function minutesOf(text: string): number {
  return Math.max(1, Math.round((text.match(/\S+/g)?.length ?? 0) / WORDS_PER_MINUTE));
}

export function minutesLeft(minutes: number, progress: number): number {
  return Math.max(1, Math.ceil(minutes * (1 - progress)));
}

export function count(value: number, one: string, many = `${one}s`): string {
  return `${value} ${value === 1 ? one : many}`;
}

export function dayLabel(iso: string): string {
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'long' }).format(new Date(iso));
}

export function documentItem(project: { id: string; name: string }, document: WorkbenchBriefDocument): ReadingItem {
  return {
    path: [project.id, document.id], source: 'document', title: document.title, sentence: document.sentence, place: project.name,
    minutes: document.minutes, questions: document.questions, updatedAt: document.updatedAt, current: document.current,
    kind: document.kind, project, document: { id: document.id, key: document.key },
  };
}

/** A version that is only a commit id says nothing to a reader; the day does. */
export function releaseTitle(release: { version: string; createdAtUtc: string }): string {
  return /^[0-9a-f]{7,40}$/i.test(release.version)
    ? `What changed on ${dayLabel(release.createdAtUtc)}`
    : `What changed in version ${release.version.replace(/^v(?=\d)/i, '')}`;
}

export function releaseItem(project: { id: string; name: string }, page: ReleasePageListItem): ReadingItem {
  const live = page.liveIn.map(environment => environment.name).join(' and ');
  return {
    path: [RELEASE_PATH, project.id, page.release.version], source: 'release', title: releaseTitle(page.release),
    sentence: `${count(page.cardCount, 'change')}.${live ? ` Live in ${live}.` : ''}`,
    // A release note is one line of about fifteen words.
    place: project.name, minutes: Math.max(1, Math.round(page.cardCount * 15 / WORDS_PER_MINUTE)), questions: 0,
    updatedAt: page.release.createdAtUtc, current: true, kind: null, project, document: null,
  };
}

export function reportItem(workspaceId: string, report: PublishedReport, member: string | null): ReadingItem {
  const first = firstSentence(report.statusReason) || plainText(report.openItems[0]?.title) || 'No open points.';
  const words = [report.statusReason, ...report.openItems.flatMap(item => [item.title, item.body])].filter(Boolean).join(' ');
  return {
    path: [REPORT_PATH, workspaceId, report.id], source: 'report', title: member ? `Report from ${member}` : 'Report of a team member',
    sentence: first, place: 'Report', minutes: minutesOf(words), questions: 0, updatedAt: report.publishedAtUtc,
    current: true, kind: null, project: null, document: null,
  };
}

export interface ReadingSection {
  readonly id: string;
  readonly title: string;
  readonly items: readonly ReadingItem[];
  /** Sections by kind show the title and the time only. */
  readonly compact: boolean;
}

export interface ReadingOverview {
  readonly continued: { readonly item: ReadingItem; readonly progress: number } | null;
  readonly sections: readonly ReadingSection[];
  /** Unread documents since the start of yesterday. */
  readonly newSinceYesterday: number;
}

export function isRead(item: ReadingItem, mark: ReadingMark | undefined): boolean {
  return !!mark?.readVersion && mark.readVersion === versionOf(item.updatedAt);
}

/** The change date to the second; the list and the document route write it with different precision. */
export function versionOf(updatedAt: string): string {
  return updatedAt.slice(0, 19);
}

/** The blocks of the list; each document stands in one of them. */
export function readingOverview(items: readonly ReadingItem[], marks: Readonly<Record<string, ReadingMark>>, now: Date): ReadingOverview {
  const markOf = (item: ReadingItem) => marks[readingKey(item)];
  const continued = items
    .filter(item => (markOf(item)?.progress ?? 0) > STARTED && !isRead(item, markOf(item)))
    .sort((a, b) => markOf(b)!.openedAt.localeCompare(markOf(a)!.openedAt))[0] ?? null;
  const newSince = now.getTime() - NEW_DAYS * DAY_MS;
  const releases = new Map<string, number>();
  const shown = items.filter(item => item.current && item !== continued).sort(newestFirst).filter(item => {
    if (item.source === 'document') return true;
    if (Date.parse(item.updatedAt) < newSince) return false;
    if (item.source === 'report') return true;
    const seen = releases.get(item.project!.id) ?? 0;
    releases.set(item.project!.id, seen + 1);
    return seen < NEW_RELEASES_PER_PROJECT;
  });
  const questions = shown.filter(item => item.questions > 0);
  const fresh = shown.filter(item => item.questions === 0 && Date.parse(item.updatedAt) >= newSince);
  const rest = shown.filter(item => item.questions === 0 && Date.parse(item.updatedAt) < newSince);
  const kinds = [...Object.keys(KIND_SECTIONS), ...new Set(rest.map(kindOf).filter(kind => !(kind in KIND_SECTIONS)))];
  const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1).getTime();
  return {
    continued: continued && { item: continued, progress: markOf(continued)!.progress },
    sections: [
      { id: 'questions', title: 'With questions for you', items: questions, compact: false },
      { id: 'new', title: 'New', items: fresh, compact: false },
      ...kinds.map(kind => ({
        id: kind, title: KIND_SECTIONS[kind] ?? kind[0].toUpperCase() + kind.slice(1), compact: true,
        items: rest.filter(item => kindOf(item) === kind),
      })),
    ].filter(section => section.items.length > 0),
    newSinceYesterday: [...shown, ...(continued?.current ? [continued] : [])]
      .filter(item => Date.parse(item.updatedAt) >= yesterday && !isRead(item, markOf(item))).length,
  };
}

/** Every word must occur in the title or the sentence; current documents come before history. */
export function searchReading(items: readonly ReadingItem[], query: string): { items: ReadingItem[]; more: boolean } {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  const found = items.filter(item => {
    const text = `${item.title} ${item.sentence}`.toLowerCase();
    return words.every(word => text.includes(word));
  }).sort((a, b) => Number(b.current) - Number(a.current) || newestFirst(a, b));
  return { items: found.slice(0, SEARCH_LIMIT), more: found.length > SEARCH_LIMIT };
}

function kindOf(item: ReadingItem): string {
  return item.kind ?? 'concept';
}

function newestFirst(a: ReadingItem, b: ReadingItem): number {
  return Date.parse(b.updatedAt) - Date.parse(a.updatedAt);
}
