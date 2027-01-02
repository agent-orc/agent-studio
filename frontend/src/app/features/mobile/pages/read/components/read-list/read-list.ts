import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { MobileHeaderActionsComponent } from '../../../../kit/mobile-header-actions/mobile-header-actions';
import { MobileStateComponent } from '../../../../kit/mobile-state/mobile-state';
import { mobileRoutePath } from '../../../../models/mobile-route';
import { MobileConnectionService } from '../../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../../services/mobile-route.service';
import {
  count, isRead, minutesLeft, readingKey, readingOverview, searchReading, type ReadingItem, type ReadingOverview, type ReadingSection,
} from '../../models/reading-item';
import { ReadingListStore } from '../../state/reading-list.store';
import { ReadingMemoryStore } from '../../state/reading-memory.store';

/** A section by kind shows this many rows until the person asks for all. */
const SECTION_ROWS = 6;

/** The list of the Read page: search, "Continue reading", questions, new documents, and the rest by kind. */
@Component({
  selector: 'app-read-list',
  imports: [NgTemplateOutlet, MobileHeaderActionsComponent, MobileStateComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './read-list.html',
  styleUrl: './read-list.scss',
})
export class ReadListComponent {
  private readonly route = inject(MobileRouteService);
  private readonly memory = inject(ReadingMemoryStore);
  protected readonly store = inject(ReadingListStore);

  protected readonly query = signal('');
  private readonly expanded = signal<ReadonlySet<string>>(new Set());
  private readonly now = new Date();
  protected readonly overview = computed(() => readingOverview(this.store.items(), this.memory.marks(), this.now));
  protected readonly results = computed(() => searchReading(this.store.items(), this.query()));
  protected readonly lead = computed(() => {
    if (this.store.state() !== 'ready') return null;
    const fresh = this.overview().newSinceYesterday;
    return fresh ? `${count(fresh, 'new document')} since yesterday.` : 'No new documents since yesterday.';
  });
  protected readonly key = readingKey;

  constructor() {
    const connection = inject(MobileConnectionService);
    connection.describe(this.store.pageState);
    connection.onReturn(() => this.store.refresh());
    this.store.refresh();
  }

  protected visible(section: ReadingSection): readonly ReadingItem[] {
    return !section.compact || this.expanded().has(section.id) ? section.items : section.items.slice(0, SECTION_ROWS);
  }

  protected showAll(id: string): void {
    this.expanded.update(ids => new Set(ids).add(id));
  }

  protected meta(item: ReadingItem): string {
    return [
      item.place, `${item.minutes} min`,
      ...(item.questions ? [count(item.questions, 'question')] : []),
      ...(item.current ? [] : ['Older document']),
      ...(isRead(item, this.memory.marks()[readingKey(item)]) ? ['Read'] : []),
    ].join(' · ');
  }

  protected continuedMeta({ item, progress }: NonNullable<ReadingOverview['continued']>): string {
    return [
      `${count(minutesLeft(item.minutes, progress), 'minute')} left`,
      ...(item.questions ? [`${count(item.questions, 'question')} inside`] : []),
    ].join(' · ');
  }

  protected href(item: ReadingItem): string {
    return '#' + mobileRoutePath({ page: 'read', subPath: item.path });
  }

  protected open(event: MouseEvent, item: ReadingItem): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.route.open('read', item.path);
  }
}
