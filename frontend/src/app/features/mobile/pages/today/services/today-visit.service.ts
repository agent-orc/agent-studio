import { Injectable, inject, signal } from '@angular/core';
import { DeviceCopyStore } from '../../../services/device-copy.store';
import { onPersonGone } from '../../../services/person';
import type { TodaySeen, TodaySource } from '../models/today-text';

/** Opening the page again within this time continues the same visit. */
const VISIT_GAP_MS = 30 * 60_000;

interface StoredVisits {
  /** What the visit before this one saw; null during the first visit on this device. */
  readonly before: TodaySeen | null;
  readonly last: TodaySeen;
}

/**
 * What the person saw on Today at the last visit on this device. The page
 * compares the server's answers with it. It lies in the copy of the phone
 * pages, so it goes with a sign-out.
 */
@Injectable({ providedIn: 'root' })
export class TodayVisitService {
  private readonly copy = inject(DeviceCopyStore);
  private readonly beforeState = signal<TodaySeen | null | undefined>(undefined);
  private last: TodaySeen | null = null;
  /** Counts how often the visits were forgotten, so a read that started before has no effect. */
  private turn = 0;

  /** Undefined until this device answered, null at the first visit. */
  readonly before = this.beforeState.asReadonly();

  constructor() {
    onPersonGone(() => {
      ++this.turn;
      this.last = null;
      this.beforeState.set(undefined);
    });
  }

  /** Call it when the page opens or comes back to the screen. */
  async open(): Promise<void> {
    const turn = this.turn;
    if (this.beforeState() === undefined) {
      const stored = await this.copy.read<StoredVisits>('today');
      if (turn !== this.turn || this.beforeState() !== undefined) return;
      this.last = stored?.value.last ?? null;
      this.beforeState.set(stored?.value.before ?? null);
    }
    if (this.last && Date.now() - this.last.at > VISIT_GAP_MS) this.beforeState.set(this.last);
  }

  /** The person sees a fresh answer of one source. The others keep what was seen before. */
  note(source: TodaySource, seen: Partial<Pick<TodaySeen, 'day' | 'steps'>> = {}): void {
    const before = this.beforeState();
    if (before === undefined) return;
    const at = Date.now();
    this.last = {
      at, read: { ...this.last?.read, [source]: at }, day: seen.day ?? this.last?.day ?? null, steps: seen.steps ?? this.last?.steps ?? null,
    };
    void this.copy.write('today', { before, last: this.last } satisfies StoredVisits, at);
  }
}
