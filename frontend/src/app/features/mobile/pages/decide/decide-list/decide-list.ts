import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileNotSentComponent } from '../../../kit/mobile-not-sent/mobile-not-sent';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import {
  DECIDE_GROUPS, DecideListService, cardKeyOf, countText, sentenceStart, waitingText, type DecideGroup, type DecideItem,
} from '../../../../decide';
import { mobileRoutePath } from '../../../models/mobile-route';
import { DecideOutboxService } from '../../../services/decide-outbox.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';

/** Reading time and choice of one item, for "about 4 minutes" on the start card. */
const MINUTES_PER_ITEM = 2 / 3;

const LABELS: Readonly<Record<DecideGroup, { segment: string; one: string; many: string; empty: string }>> = {
  questions: { segment: 'Questions', one: 'question', many: 'questions', empty: 'No question waits for you.' },
  accept: { segment: 'Accept', one: 'finished card', many: 'finished cards', empty: 'No finished work waits for you.' },
  stuck: { segment: 'Stuck', one: 'stuck card', many: 'stuck cards', empty: 'Nothing is stuck.' },
};

/** Everything that waits for the person, in three groups, longest wait first. */
@Component({
  selector: 'app-mobile-decide-list',
  imports: [MobileLinkDirective, MobileNotSentComponent, MobilePageComponent, MobileStateComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-list.html',
  styleUrl: './decide-list.scss',
})
export class DecideListComponent {
  protected readonly cardKeyOf = cardKeyOf;
  protected readonly list = inject(DecideListService);
  protected readonly outbox = inject(DecideOutboxService);
  private readonly route = inject(MobileRouteService);

  protected readonly items = computed(() => this.list.of(this.list.group()));
  protected readonly labels = computed(() => LABELS[this.list.group()]);
  protected readonly lead = computed(() => {
    if (this.list.state() !== 'ready') return null;
    const open = this.list.of('questions').length;
    return open === 0 ? 'No question is waiting for you.' : open === 1 ? '1 question is waiting for you.' : `${open} questions are waiting for you.`;
  });
  protected readonly segments = computed(() => DECIDE_GROUPS.map(value => ({
    value, label: `${LABELS[value].segment} ${this.list.of(value).length}`, testid: `decide-segment-${value}`,
  })));
  protected readonly effort = computed(() => {
    const { one, many } = this.labels();
    const minutes = Math.max(1, Math.round(this.items().length * MINUTES_PER_ITEM));
    return `${countText(this.items().length, one, many)}, about ${countText(minutes, 'minute', 'minutes')}`;
  });

  constructor() {
    inject(MobileConnectionService).describe(this.list.pageState);
    void this.list.load();
    inject(DestroyRef).onDestroy(() => this.list.openedAnswered.set(false));
  }

  protected meta(item: DecideItem): string {
    return sentenceStart([item.projectName, waitingText(item, Date.now())].filter(Boolean).join(' · '));
  }

  protected href(item: DecideItem): string {
    return '#' + mobileRoutePath({ page: 'decide', subPath: [item.occurrenceId] });
  }

  protected start(): void {
    const [first] = this.list.startWalk(this.list.group());
    if (first) this.route.open('decide', [first.occurrenceId]);
  }

  protected open(event: MouseEvent, item: DecideItem): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.list.startWalk(item.group);
    this.route.open('decide', [item.occurrenceId]);
  }
}
