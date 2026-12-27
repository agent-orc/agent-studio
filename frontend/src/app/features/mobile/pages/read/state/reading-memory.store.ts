import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { AuthSessionState, MOBILE_READING_STORAGE_KEY } from '../../../../../services/auth.service';
import { READ_TO_END } from '../models/reading-item';

export type ReadingSegment = 'short' | 'full' | 'contents';
export type ReadingTextSize = 'small' | 'medium' | 'large';

/** What this device remembers about one document. */
export interface ReadingMark {
  readonly openedAt: string;
  readonly segment: ReadingSegment;
  readonly textSize: ReadingTextSize;
  /** Place in the full text, from 0 to 1. */
  readonly progress: number;
  /** The change date of the document when it was read to the end; a later change makes it new again. */
  readonly readVersion: string | null;
  /** Questions with an answer that is not sent yet; the answers themselves are in the shared decision draft. */
  readonly answered: readonly string[];
}

const MAX_MARKS = 300;
const FRESH: Omit<ReadingMark, 'openedAt' | 'textSize'> = { segment: 'short', progress: 0, readVersion: null, answered: [] };

/** Position, text size and read marks per document in local storage. `AuthService.logout` deletes them. */
@Injectable({ providedIn: 'root' })
export class ReadingMemoryStore {
  private readonly state = signal<Readonly<Record<string, ReadingMark>>>(readMarks());
  readonly marks = this.state.asReadonly();

  constructor() {
    const subscription = inject(AuthSessionState).signedOut.subscribe(() => this.state.set({}));
    inject(DestroyRef).onDestroy(() => subscription.unsubscribe());
  }

  /** Marks the document as opened now. A new document starts with the text size used last. */
  open(key: string): ReadingMark {
    const marks = this.state();
    const latest = Object.values(marks).sort((a, b) => b.openedAt.localeCompare(a.openedAt))[0];
    const known = marks[key];
    return this.write(key, {
      ...(known ?? { ...FRESH, textSize: latest?.textSize ?? 'medium' }),
      // A document read to the end opens at its start again.
      progress: known && known.progress < READ_TO_END ? known.progress : 0,
      openedAt: new Date().toISOString(),
    });
  }

  update(key: string, change: Partial<Omit<ReadingMark, 'openedAt'>>): void {
    const mark = this.state()[key];
    if (mark) this.write(key, { ...mark, ...change });
  }

  private write(key: string, mark: ReadingMark): ReadingMark {
    const entries = Object.entries({ ...this.state(), [key]: mark });
    if (entries.length > MAX_MARKS) entries.sort((a, b) => b[1].openedAt.localeCompare(a[1].openedAt)).splice(MAX_MARKS);
    const marks = Object.fromEntries(entries);
    this.state.set(marks);
    try { localStorage.setItem(MOBILE_READING_STORAGE_KEY, JSON.stringify(marks)); } catch { /* Storage blocked or full: kept for this visit. */ }
    return mark;
  }
}

function readMarks(): Record<string, ReadingMark> {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(MOBILE_READING_STORAGE_KEY) ?? '{}');
    if (typeof parsed !== 'object' || parsed === null) return {};
    return Object.fromEntries(Object.entries(parsed).filter((entry): entry is [string, ReadingMark] => isMark(entry[1])));
  } catch {
    return {};
  }
}

function isMark(value: unknown): value is ReadingMark {
  const mark = value as Partial<ReadingMark> | null;
  return typeof mark === 'object' && mark !== null && typeof mark.openedAt === 'string'
    && ['short', 'full', 'contents'].includes(mark.segment as string)
    && ['small', 'medium', 'large'].includes(mark.textSize as string)
    && typeof mark.progress === 'number' && mark.progress >= 0 && mark.progress <= 1
    && (mark.readVersion === null || typeof mark.readVersion === 'string')
    && Array.isArray(mark.answered) && mark.answered.every(id => typeof id === 'string');
}
