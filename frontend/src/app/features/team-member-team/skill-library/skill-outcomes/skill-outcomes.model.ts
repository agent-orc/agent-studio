import { skillDetailPath } from '../skill-library.model';

/**
 * The figures of the outcomes route (AGT-5261) for one project or a total. A null figure is
 * unknown: a missing card leaves state figures unknown, a missing review source leaves the
 * fix rounds and findings unknown.
 */
export interface SkillOutcomeFigures {
  cardsReached: number;
  cardsOpen: number | null;
  terminalCards: number | null;
  acceptedTerminalCards: number | null;
  meanFixRounds: number | null;
  cardsWithFindings: number | null;
}

interface SkillOutcomeProject {
  projectId: string;
  figures: SkillOutcomeFigures;
}

/** One recorded skill version; `version` is null when the delivery recorded none. */
interface SkillOutcomeVersion {
  version: string | null;
  projects: SkillOutcomeProject[];
  total: SkillOutcomeFigures;
}

export interface SkillOutcomesResponse {
  interpretation: string;
  from: string | null;
  to: string | null;
  versions: SkillOutcomeVersion[];
}

/** The deliveries route (AGT-5260); only the distinct delivered attempt count is read here. */
export interface SkillDeliveriesCount {
  delivered: number;
}

/** A project row or the total row of one version: the outcome figures plus the delivery count. */
export interface SkillOutcomeRowFigures extends SkillOutcomeFigures {
  /** Distinct attempts that received the skill; null when it could not be read. */
  delivered: number | null;
}

export interface SkillOutcomeRow extends SkillOutcomeRowFigures {
  id: string;
  label: string;
  total: boolean;
}

export function skillOutcomesPath(workspaceId: string, skillId: string): string {
  return skillDetailPath(workspaceId, skillId) + '/outcomes';
}

/**
 * The deliveries of one version and project in the outcomes window, asking for a single
 * event because only the `delivered` count, which ignores paging, is read.
 */
export function skillDeliveriesPath(workspaceId: string, skillId: string, version: string, projectId: string,
  from: string | null, to: string | null): string {
  const query = new URLSearchParams({ projectId, version, pageSize: '1' });
  if (from) query.set('from', from);
  if (to) query.set('to', to);
  return skillDetailPath(workspaceId, skillId) + '/deliveries?' + query.toString();
}

/**
 * The total of the visible rows, by the rule of the outcomes route: each count is the sum
 * of the rows and the fix-round mean is weighted by terminal cards. A figure is unknown
 * when any row is unknown for it; the mean is also unknown without terminal cards.
 */
export function totalOf(rows: readonly SkillOutcomeRowFigures[]): SkillOutcomeRowFigures {
  const sum = (pick: (row: SkillOutcomeRowFigures) => number | null): number | null =>
    rows.every(row => pick(row) !== null) ? rows.reduce((total, row) => total + (pick(row) ?? 0), 0) : null;
  const terminal = sum(row => row.terminalCards);
  const meansKnown = rows.every(row => row.meanFixRounds !== null && row.terminalCards !== null);
  return {
    delivered: sum(row => row.delivered),
    cardsReached: rows.reduce((total, row) => total + row.cardsReached, 0),
    cardsOpen: sum(row => row.cardsOpen),
    terminalCards: terminal,
    acceptedTerminalCards: sum(row => row.acceptedTerminalCards),
    meanFixRounds: terminal && meansKnown
      ? rows.reduce((total, row) => total + (row.meanFixRounds ?? 0) * (row.terminalCards ?? 0), 0) / terminal
      : null,
    cardsWithFindings: sum(row => row.cardsWithFindings),
  };
}

const MEAN_FORMAT = new Intl.NumberFormat('en', { maximumFractionDigits: 2 });

/** A figure as shown in the table; null reads "Unknown". */
export function figureText(value: number | null, mean = false): string {
  if (value === null) return 'Unknown';
  return mean ? MEAN_FORMAT.format(value) : String(value);
}

export function versionLabel(version: string | null): string {
  return version === null ? 'Unknown version' : 'v' + version;
}
