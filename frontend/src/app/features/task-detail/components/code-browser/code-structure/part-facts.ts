import { formatDate } from '@angular/common';
import type { CardPart, CardStructureView } from '../../../../../models/card-structure.model';

/** Shown for every value that was not measured. */
export const MISSING = '–';

export const number = (value: number): string => value.toLocaleString('en-US');
export const count = (value: number, noun: string): string => `${number(value)} ${noun}${value === 1 ? '' : 's'}`;

/** `14 files, +620 −25`. */
export const changeText = (part: Pick<CardPart, 'files' | 'added' | 'removed'>): string =>
  `${count(part.files, 'file')}, +${number(part.added)} −${number(part.removed)}`;

/** Rounded down, so "100 %" always means every line. Null when no line of the part was measured. */
export const testedShare = (part: Pick<CardPart, 'coveredLines' | 'lines'>): number | null =>
  part.lines && part.coveredLines !== null ? Math.floor(part.coveredLines / part.lines * 100) : null;

export function testedText(part: Pick<CardPart, 'coveredLines' | 'lines'>): string {
  const share = testedShare(part);
  return `${share === null ? MISSING : `${share} %`} with a test`;
}

export const usesText = (uses: number): string => uses === 1 ? 'once' : `${number(uses)} times`;

export const NOT_MEASURED = 'The product has not been measured yet.';

/** Names the measured commits that do not contain the change yet, or null. */
export function measuredNote(view: Pick<CardStructureView, 'measurement' | 'coverage'>): string | null {
  const text = (at: { commit: string; at: string }): string =>
    `measured at ${at.commit.slice(0, 8)} on ${formatDate(at.at, 'd MMM, HH:mm', 'en-US')}`;
  const uses = view.measurement?.olderThanChange ? view.measurement : null;
  const tests = view.coverage?.olderThanChange ? view.coverage : null;
  if (uses && tests && uses.commit === tests.commit) return `${text(uses)}, without this change`;
  const notes = [...(uses ? [`code ${text(uses)}`] : []), ...(tests ? [`tests ${text(tests)}`] : [])];
  return notes.length ? `${notes.join(', ')}, without this change` : null;
}
