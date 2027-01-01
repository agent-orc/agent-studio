import { ChangeDetectionStrategy, Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import {
  EMPTY_TEXT, FILTERS, JournalEntryComponent, JournalStepsComponent, JournalStore, JournalThumbComponent, decisionHref, metaText, type JournalEntry, type JournalFilter,
} from '../../../journal';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import type { MobilePageState } from '../../models/state-line';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileRouteService } from '../../services/mobile-route.service';

const EVERYTHING = { workspace: null, project: null };

/** The journal on the phone (AGT-5599): the list, `#/m/journal`, and one entry per screen, `…/<entry>`. */
@Component({
  selector: 'app-mobile-journal-page',
  imports: [
    JournalEntryComponent, JournalStepsComponent, JournalThumbComponent, MobileLinkDirective, MobilePageComponent, MobileStateComponent, SegmentedControlComponent,
  ],
  providers: [JournalStore],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './journal.html',
  styleUrl: './journal.scss',
})
export class MobileJournalPageComponent {
  protected readonly store = inject(JournalStore);
  private readonly route = inject(MobileRouteService);
  private readonly connection = inject(MobileConnectionService);

  protected readonly filters = FILTERS;
  protected readonly empty = computed(() => EMPTY_TEXT[this.store.filter()]);
  protected readonly entryId = computed(() => this.route.subPath()[0] ?? null);
  protected readonly entry = computed(() => {
    const id = this.entryId();
    return id === null ? null : this.store.entry(id);
  });
  protected readonly decision = computed(() => {
    const entry = this.entry();
    return entry && decisionHref(entry, true);
  });
  /** Why the entry of the address does not show; null while it is read. */
  protected readonly missing = signal<Awaited<ReturnType<JournalStore['open']>>>(null);

  constructor() {
    this.connection.describe(computed<MobilePageState>(() => ({
      at: this.store.readAt(), fromCopy: false, failed: this.store.failure() !== null,
    })));
    this.connection.onReturn(() => this.load());
    void this.store.visit();
    void this.store.show(EVERYTHING);
    effect(() => {
      const id = this.entryId();
      untracked(() => { if (id !== null) void this.read(id); });
    });
  }

  protected load(): void {
    void this.store.load();
    const id = this.entryId();
    if (id !== null) void this.read(id);
  }

  protected filter(kind: JournalFilter): void {
    void this.store.show(EVERYTHING, kind);
  }

  protected meta(entry: JournalEntry): string {
    return metaText(entry, this.store.clock(), true);
  }

  protected back(): void {
    this.route.up();
  }

  private async read(id: string): Promise<void> {
    this.missing.set(null);
    const missing = await this.store.open(id);
    if (id === this.entryId()) this.missing.set(missing);
  }
}
