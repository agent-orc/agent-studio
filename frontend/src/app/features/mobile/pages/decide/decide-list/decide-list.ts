import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DECISION_STEPS, decisionStepIndex } from '../../../../../models/decision-progress.model';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileNotSentComponent } from '../../../kit/mobile-not-sent/mobile-not-sent';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import {
  DECIDE_GROUPS, DecideListService, OWNER_CHECK_TEXT, countText, sentenceStart, waitingText,
  type DecideAnswered, type DecideGroup, type DecideItem,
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

interface DecideSection {
  readonly title: string | null;
  readonly items: readonly DecideItem[];
}

/** Everything that waits for the person, in three groups, longest wait first. */
@Component({
  selector: 'app-mobile-decide-list',
  imports: [MobileNotSentComponent, MobilePageComponent, MobileStateComponent, SegmentedControlComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-list.html',
  styleUrl: './decide-list.scss',
})
export class DecideListComponent {
  protected readonly list = inject(DecideListService);
  protected readonly outbox = inject(DecideOutboxService);
  private readonly route = inject(MobileRouteService);

  protected readonly items = computed(() => this.list.of(this.list.group()));
  /** AGT-5490: finished cards that only the Owner may accept come first, under their own heading. */
  protected readonly sections = computed((): readonly DecideSection[] => {
    const owner = this.items().filter(item => item.ownerReason);
    const others = this.items().filter(item => !item.ownerReason);
    return [
      { title: owner.length ? 'Finished, only you can accept' : null, items: owner },
      { title: owner.length ? 'Other finished cards' : null, items: others },
    ].filter(section => section.items.length > 0);
  });
  protected readonly checkText = OWNER_CHECK_TEXT;
  protected readonly labels = computed(() => LABELS[this.list.group()]);
  protected readonly lead = computed(() => {
    if (this.list.state() !== 'ready') return null;
    const open = this.list.of('questions').length;
    return open === 0 ? 'No question is waiting for you.' : open === 1 ? '1 question is waiting for you.' : `${open} questions are waiting for you.`;
  });
  protected readonly segments = computed(() => DECIDE_GROUPS.map(value => ({
    value, label: `${LABELS[value].segment} ${this.list.of(value).length}`, testid: `decide-segment-${value}`,
  })));

  constructor() {
    inject(MobileConnectionService).describe(this.list.pageState);
    void this.list.load();
    inject(DestroyRef).onDestroy(() => this.list.openedAnswered.set(false));
  }

  protected meta(item: DecideItem): string {
    return sentenceStart([item.projectName, waitingText(item, Date.now())].filter(Boolean).join(' · '));
  }

  protected step(answer: DecideAnswered): (typeof DECISION_STEPS)[number] {
    return DECISION_STEPS[decisionStepIndex(answer.step)];
  }

  protected href(item: DecideItem): string {
    return '#' + mobileRoutePath({ page: 'decide', subPath: [item.occurrenceId] });
  }

  protected effort({ items }: DecideSection): string {
    const { one, many } = this.labels();
    const minutes = Math.max(1, Math.round(items.length * MINUTES_PER_ITEM));
    return `${countText(items.length, one, many)}, about ${countText(minutes, 'minute', 'minutes')}`;
  }

  protected start({ items: [first] }: DecideSection): void {
    this.list.startWalk(first);
    this.route.open('decide', [first.occurrenceId]);
  }

  protected open(event: MouseEvent, item: DecideItem): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.list.startWalk(item);
    this.route.open('decide', [item.occurrenceId]);
  }
}
