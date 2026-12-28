import { moment } from '../pages/now/models/now-text';
import type { BriefState } from './project-brief';
import { numberWord } from './words';

/** One UTC day; a day without a reading is missing. */
interface ServerDay {
  readonly day: string;
  readonly processor: number | null;
  readonly memory: number | null;
  readonly disk: number | null;
}

/** One machine with everything that runs on it. */
export interface ServerBrief {
  readonly id: string;
  readonly name: string;
  readonly job: string;
  readonly state: BriefState;
  readonly sentence: string;
  /** Percent, like memory and disk; null when nobody measures it. */
  readonly processor: number | null;
  readonly memory: number | null;
  readonly disk: number | null;
  readonly readingAt: string | null;
  readonly running: number | null;
  readonly freePlaces: number | null;
  readonly hold: string | null;
  readonly forecast: string | null;
  /** Null for a server that stores no data. */
  readonly backup: { readonly lastGoodAt: string | null; readonly unread?: boolean } | null;
  readonly cards: readonly { readonly key: string; readonly title: string; readonly project: string }[];
  readonly history: readonly ServerDay[];
}

/** `GET /api/operator/servers/brief`. */
export interface ServersBrief {
  readonly at: string;
  readonly servers: readonly ServerBrief[];
  /** This person may not see the servers. */
  readonly restricted?: boolean;
  /** The last kind of detail the server left out to keep the answer small. */
  readonly shortened?: 'cards' | 'history';
}

/** The answer of the server, or null when it is not a brief. */
export function readServersBrief(value: unknown): ServersBrief | null {
  const brief = value as Partial<ServersBrief> | null;
  return Array.isArray(brief?.servers) && typeof brief.at === 'string' ? brief as ServersBrief : null;
}

/** The disk needs a look above this share; the lines show it as the target. */
export const FULL_PERCENT = 90;
const MEASURES = [{ id: 'processor', name: 'Processor' }, { id: 'memory', name: 'Memory' }, { id: 'disk', name: 'Disk' }] as const;

/** The line below the title: how many servers need a look, or that all are fine. */
export function serversLead(servers: readonly ServerBrief[]): string | null {
  if (servers.length === 0) return null;
  const looks = servers.filter(server => server.state === 'warning').length;
  const unknown = servers.filter(server => server.state === 'none').length;
  const all = numberWord(servers.length).toLowerCase();
  if (servers.length === 1) return looks ? 'The server needs a look.' : unknown ? 'Nobody measures the server yet.' : 'The server is fine.';
  if (looks === servers.length) return `All ${all} servers need a look.`;
  if (looks > 0) return `${numberWord(looks)} of ${all} servers ${looks === 1 ? 'needs' : 'need'} a look.`;
  return unknown > 0 ? `No server needs a look. ${numberWord(unknown)} of ${all} ${unknown === 1 ? 'is' : 'are'} not measured.`
    : `All ${all} servers are fine.`;
}

/** The number on Today. */
export function serversTile(servers: readonly ServerBrief[]): { readonly value: string; readonly text: string } | null {
  if (servers.length === 0) return null;
  const looks = servers.filter(server => server.state === 'warning').length;
  const fine = servers.filter(server => server.state === 'ok').length;
  return looks > 0 ? { value: `${looks} of ${servers.length}`, text: looks === 1 ? 'needs a look' : 'need a look' }
    : { value: `${fine} of ${servers.length}`, text: fine === 1 ? 'is fine' : 'are fine' };
}

export interface ServerLoad {
  readonly name: string;
  readonly percent: number | null;
  /** The value itself is a reason for a look. A busy processor or a full memory alone is none. */
  readonly high: boolean;
}

export function serverLoads(server: ServerBrief): readonly ServerLoad[] {
  return MEASURES.map(({ id, name }) => {
    const value = server[id];
    return { name, percent: value === null ? null : Math.round(value), high: id === 'disk' && value !== null && value > FULL_PERCENT };
  });
}

export interface ServerLine {
  readonly id: string;
  readonly name: string;
  readonly series: readonly (number | null)[];
  readonly labels: readonly string[];
  /** What a value of the line is, and the value of now where it differs. */
  readonly text: string;
  readonly measured: boolean;
}

const DAY_MS = 86_400_000;

function dayLabel(day: string): string {
  return new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', timeZone: 'UTC' }).format(new Date(`${day}T00:00:00Z`));
}

/** The three lines, from the first stored day to the last one. A day without a value stays a gap. */
export function serverLines(server: ServerBrief): readonly ServerLine[] {
  const { history } = server;
  const first = history.length > 0 ? Date.parse(history[0].day) : 0;
  const days = history.length === 0 ? [] : Array.from(
    { length: Math.round((Date.parse(history[history.length - 1].day) - first) / DAY_MS) + 1 },
    (_, index) => new Date(first + index * DAY_MS).toISOString().slice(0, 10));
  return MEASURES.map(({ id, name }) => {
    const now = server[id];
    const stored = history.some(day => day[id] !== null);
    const text = !stored && now === null ? 'Nobody measures this here.'
      : !stored ? `The last reading was ${Math.round(now!)} %. The first day is still to come.`
      : id === 'disk' ? 'The last value of each day.'
      : `The average of each day.${now === null ? '' : ` The last reading was ${Math.round(now)} %.`}`;
    return {
      id, name, text, measured: stored || now !== null,
      series: days.map(day => history.find(entry => entry.day === day)?.[id] ?? null),
      labels: days.map(dayLabel),
    };
  });
}

/** "Today, 02:10" or "22 December, 23:30". */
function when(value: string, now: Date): string {
  const at = moment(value, now, Intl.DateTimeFormat('en-GB').resolvedOptions().timeZone);
  return at.includes(',') ? at : `Today, ${at}`;
}

export function readingText(server: ServerBrief, now: Date): string {
  return server.readingAt ? `Last reading: ${when(server.readingAt, now).replace('Today', 'today')}` : 'There is no reading yet.';
}

export function backupText({ backup }: ServerBrief, now: Date): string {
  if (!backup) return 'Not needed. This server does not hold the data of the Studio.';
  if (backup.unread) return 'Not available right now';
  return backup.lastGoodAt ? when(backup.lastGoodAt, now) : 'No good backup yet';
}

/** Below the running cards: how many more could run here. Null when nobody knows, or when the server is closed or silent. */
export function placesText({ running, freePlaces, hold }: ServerBrief): string | null {
  if (freePlaces === null || hold) return null;
  const more = running ? ' more' : '';
  return freePlaces === 0 ? 'There is no room for more.' : `There is room for ${numberWord(freePlaces).toLowerCase()}${more}.`;
}
