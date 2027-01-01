import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { GoalJournalEntry } from '../../../models/project-goals.model';
import { ProjectGoalsService } from '../../../services/project-goals.service';
import {
  appendJournal, filterJournal, JOURNAL_FILTERS, journalAuthorLabel, journalKindLabel, type JournalFilter,
} from '../goal-page.model';

/** Entries per page (the route's default and the card's page size). */
const JOURNAL_PAGE_SIZE = 50;

/**
 * U5 of the goal page (AGT-5290): the goal journal of AGT-5284, newest first,
 * in pages of 50. "Load older" passes the page's `nextBefore` (the `at` of
 * the last entry with its id as tie-break) as `before`. The kind filter
 * (DR-11) narrows the loaded entries; the route has no kind parameter.
 */
@Component({
  selector: 'app-goal-journal',
  imports: [DatePipe, LoadingSurfaceComponent, SegmentedControlComponent],
  templateUrl: './goal-journal.html',
  styleUrl: './goal-journal.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalJournalComponent {
  readonly projectId = input.required<string>();
  readonly goalKey = input.required<string>();
  /** The goal revision; a write such as Pause adds an entry, so a new revision reads the first page again. */
  readonly revision = input<string | null>(null);

  private readonly goals = inject(ProjectGoalsService);

  readonly entries = signal<GoalJournalEntry[]>([]);
  readonly nextBefore = signal<string | null>(null);
  readonly loading = signal(false);
  readonly loadingOlder = signal(false);
  readonly error = signal('');
  readonly olderError = signal('');
  readonly filter = signal<JournalFilter>('all');
  private request = 0;

  readonly filters = JOURNAL_FILTERS;
  readonly shown = computed(() => filterJournal(this.entries(), this.filter()));
  readonly filterLabel = computed(() => JOURNAL_FILTERS.find(option => option.value === this.filter())?.label.toLowerCase() ?? '');
  readonly kindLabel = journalKindLabel;
  readonly authorLabel = journalAuthorLabel;

  constructor() {
    effect(() => {
      const project = this.projectId();
      const key = this.goalKey();
      this.revision();
      untracked(() => this.load(project, key));
    });
  }

  load(project = this.projectId(), key = this.goalKey()): void {
    const request = ++this.request;
    this.entries.set([]);
    this.nextBefore.set(null);
    this.error.set('');
    this.olderError.set('');
    this.loadingOlder.set(false);
    this.loading.set(true);
    this.goals.journal(project, key, null, JOURNAL_PAGE_SIZE).subscribe({
      next: page => {
        if (request !== this.request) return;
        this.entries.set(page?.entries ?? []);
        this.nextBefore.set(page?.nextBefore ?? null);
        this.loading.set(false);
      },
      error: () => {
        if (request !== this.request) return;
        this.loading.set(false);
        this.error.set('The journal could not be loaded.');
      },
    });
  }

  loadOlder(): void {
    const before = this.nextBefore();
    if (!before || this.loadingOlder()) return;
    const request = this.request;
    this.loadingOlder.set(true);
    this.olderError.set('');
    this.goals.journal(this.projectId(), this.goalKey(), before, JOURNAL_PAGE_SIZE).subscribe({
      next: page => {
        if (request !== this.request) return;
        this.entries.set(appendJournal(this.entries(), page?.entries ?? []));
        this.nextBefore.set(page?.nextBefore ?? null);
        this.loadingOlder.set(false);
      },
      error: () => {
        if (request !== this.request) return;
        this.loadingOlder.set(false);
        this.olderError.set('Older entries could not be loaded.');
      },
    });
  }
}
