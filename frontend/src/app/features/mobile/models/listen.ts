import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ROUND_ROLE_TITLES } from '../../../domain/morning-round/round-roles';
import { joinWords, numberWord } from './words';

type EpisodeKind = 'update' | 'decisions';
type ChapterKind = 'situation' | 'news' | 'question' | 'running';
/** Whether an episode has sound, or why it has none. */
type EpisodeSound = 'ready' | 'off' | 'no-key' | 'limit' | 'preparing' | 'none';

interface EpisodeSpeaker {
  readonly role: string;
  /** Null while nobody holds the role. */
  readonly name: string | null;
}

/** One episode of `GET /api/operator/daily-update/episodes`. */
export interface EpisodeSummary {
  readonly id: string;
  readonly kind: EpisodeKind;
  /** Local day of the workspace, `yyyy-MM-dd`. */
  readonly date: string;
  readonly writtenAt: string;
  /** The measured length; null while a chapter has no sound. */
  readonly seconds: number | null;
  readonly questions: number;
  readonly chapters: readonly ChapterKind[];
  readonly speakers: readonly EpisodeSpeaker[];
  readonly sound: EpisodeSound;
}

export interface EpisodeList {
  readonly episodes: readonly EpisodeSummary[];
  /** When the next episode is written. */
  readonly next: string;
}

export interface EpisodeChapter {
  readonly kind: ChapterKind;
  readonly title: string;
  readonly speaker: EpisodeSpeaker;
  readonly text: string;
  readonly seconds: number | null;
  readonly soundUrl: string | null;
  /** The question the chapter ends with. */
  readonly occurrenceId: string | null;
}

export interface EpisodeDetail {
  readonly episode: EpisodeSummary;
  readonly chapters: readonly EpisodeChapter[];
}

const DAY_MS = 86_400_000;

/** The Studio writes a day in its own time zone; the name of the day must not move with the one of the phone. */
function day(date: string, options: Intl.DateTimeFormatOptions): string {
  return new Intl.DateTimeFormat('en-GB', { ...options, timeZone: 'UTC' }).format(new Date(`${date}T00:00:00Z`));
}

function count(value: number, unit: string): string {
  return `${value} ${unit}${value === 1 ? '' : 's'}`;
}

/** "Your update for Sunday" or "Five decisions to listen to". */
export function episodeTitle(episode: EpisodeSummary): string {
  if (episode.kind === 'update') return `Your update for ${day(episode.date, { weekday: 'long' })}`;
  return `${numberWord(episode.questions)} ${episode.questions === 1 ? 'decision' : 'decisions'} to listen to`;
}

/** What the episode is about, from the chapters it has. */
export function episodeLead(episode: EpisodeSummary): string {
  if (episode.kind === 'decisions') return 'Each question with its choices. Answer with a tap or later.';
  return `${joinWords([
    episode.chapters.includes('news') ? 'What happened' : 'How things are',
    ...(episode.questions > 0 ? [`${numberWord(episode.questions).toLowerCase()} ${episode.questions === 1 ? 'question' : 'questions'}`] : []),
    'what runs without you',
  ])}.`;
}

/** "2 min"; below a minute "40 sec". */
export function lengthText(seconds: number): string {
  return seconds < 55 ? `${Math.max(1, Math.round(seconds))} sec` : `${Math.round(seconds / 60)} min`;
}

/** "0:23" */
export function clockText(seconds: number): string {
  const whole = Math.max(0, Math.round(seconds));
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

/** "2 min · 1 question", "Text only · 1 question"; a line may break only between the parts. */
export function episodeSize(episode: EpisodeSummary): string {
  return [
    episode.seconds !== null ? lengthText(episode.seconds) : SOUND_STATES[episode.sound].label,
    episode.questions > 0 ? count(episode.questions, 'question') : 'No question',
  ].map(part => part.replaceAll(' ', '\u00a0')).join(' · ');
}

function dayName(at: Date, now: Date): string {
  const days = Math.round((new Date(at.toDateString()).getTime() - new Date(now.toDateString()).getTime()) / DAY_MS);
  if (days === 0) return 'Today';
  if (days === -1) return 'Yesterday';
  if (days === 1) return 'Tomorrow';
  return new Intl.DateTimeFormat('en-GB', { weekday: 'long' }).format(at);
}

/** "Today, 06:45" in the time of the phone. */
export function dayTime(at: string, now: Date): string {
  const date = new Date(at);
  return `${dayName(date, now)}, ${new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit', hour12: false }).format(date)}`;
}

/** The update of the last 24 hours; without one Today shows nothing. */
export function latestUpdate(list: EpisodeList | null, now: number): EpisodeSummary | null {
  return list?.episodes.find(episode => episode.kind === 'update' && now - Date.parse(episode.writtenAt) < DAY_MS) ?? null;
}

/** `ready` without a length means that a chapter could not be recorded. */
const SOUND_STATES: Readonly<Record<EpisodeSound, { tone: StatusTone; label: string; text: string }>> = {
  ready: { tone: 'neutral', label: 'Not all with sound', text: 'Some chapters could not be recorded. You can read them here.' },
  off: { tone: 'neutral', label: 'Text only', text: 'The sound is switched off. The Owner switches it on in the settings of the project.' },
  'no-key': { tone: 'neutral', label: 'Text only', text: 'The workspace has no key for the voices of Google.' },
  limit: { tone: 'warning', label: 'Monthly limit reached', text: 'No more sound is made until next month. You can read everything here.' },
  preparing: { tone: 'info', label: 'Sound is on its way', text: 'The team is still recording. You can read everything here.' },
  none: { tone: 'neutral', label: 'Text only', text: 'There is no sound for this episode.' },
};

/** Why an episode has no sound, or not all of it; null when nothing is missing. */
export function soundState(episode: EpisodeSummary): { readonly tone: StatusTone; readonly label: string; readonly text: string } | null {
  return episode.seconds !== null && episode.sound === 'ready' ? null : SOUND_STATES[episode.sound];
}

/** The name of the member, or of the role while nobody holds it. */
export function speakerName(speaker: EpisodeSpeaker): string {
  return speaker.name ?? ROUND_ROLE_TITLES.find(role => role.id === speaker.role)?.title ?? 'The team';
}

/** The first chapter with sound from `start` on; null when there is none. */
export function nextSpoken(chapters: readonly EpisodeChapter[], start: number): number | null {
  const index = chapters.findIndex((chapter, position) => position >= start && chapter.soundUrl !== null);
  return index < 0 ? null : index;
}

/** The server's list, or null when the answer is something else. */
export function readEpisodeList(value: unknown): EpisodeList | null {
  const list = value as EpisodeList | null;
  return Array.isArray(list?.episodes) && typeof list?.next === 'string' ? list : null;
}
