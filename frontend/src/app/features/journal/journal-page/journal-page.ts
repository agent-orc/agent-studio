import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { JournalEntryComponent } from '../journal-entry/journal-entry';
import { JournalStepsComponent } from '../journal-steps/journal-steps';
import { JournalThumbComponent } from '../journal-thumb/journal-thumb';
import type { JournalEntry, JournalFilter } from '../models/journal.model';
import { EMPTY_TEXT, FILTERS, metaText } from '../models/journal-text';
import { JournalStore } from '../state/journal.store';

/**
 * The page Journal of the Work group (AGT-5599): the entries on the left, the
 * opened one on the right. In a narrow window the opened entry takes the place
 * of the list.
 */
@Component({
  selector: 'app-journal-page',
  imports: [AppTooltipDirective, JournalEntryComponent, JournalStepsComponent, JournalThumbComponent, SegmentedControlComponent],
  providers: [JournalStore],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './journal-page.html',
  styleUrl: './journal-page.scss',
})
export class JournalPageComponent {
  /** Owner and operator sessions, like the other pages of the shell. */
  readonly allowed = input(true);
  /** The workspace of the header; empty for all of them. */
  readonly workspace = input('');
  /** The chosen project; null for every project of the workspace. */
  readonly project = input<string | null>(null);

  protected readonly store = inject(JournalStore);
  protected readonly filters = FILTERS;
  private readonly openedId = signal<string | null>(null);
  protected readonly opened = computed(() => this.store.entries()?.find(entry => entry.id === this.openedId()) ?? null);
  /** Without a choice the newest entry is open; a narrow window shows the list then. */
  protected readonly shown = computed(() => this.opened() ?? this.store.entries()?.[0] ?? null);
  protected readonly empty = computed(() => EMPTY_TEXT[this.store.filter()]);

  constructor() {
    effect(() => {
      if (!this.allowed()) return;
      const scope = { workspace: this.workspace() || null, project: this.project() };
      untracked(() => {
        this.openedId.set(null);
        void this.store.show(scope);
      });
    });
    effect(() => { if (this.allowed()) untracked(() => void this.store.visit()); });
  }

  protected filter(kind: JournalFilter): void {
    this.openedId.set(null);
    void this.store.show({ workspace: this.workspace() || null, project: this.project() }, kind);
  }

  protected open(entry: JournalEntry): void {
    this.openedId.set(entry.id);
  }

  protected close(): void {
    this.openedId.set(null);
  }

  protected meta(entry: JournalEntry): string {
    return metaText(entry, this.store.clock(), !this.project());
  }

  /** The full texts, when the row shows shortened ones. */
  protected tooltip(entry: JournalEntry): string | null {
    const cut = [entry.title === entry.fullTitle ? null : entry.fullTitle, entry.sentence === entry.fullSentence ? null : entry.fullSentence];
    return cut.filter(Boolean).join('\n') || null;
  }
}
