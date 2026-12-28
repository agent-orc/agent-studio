import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, inject, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DECISION_STEPS, decisionStepIndex } from '../../../../../models/decision-progress.model';
import {
  DecideListService, SHOWN_FIRST, cardKeyOf, decideLead, decideOrder, effortText, kindName, orderedItems,
  type DecideAnswered, type DecideItem, type DecideOrderGroup,
} from '../../../../decide';
import { MobileLinkDirective } from '../../../kit/mobile-link/mobile-link';
import { MobileNotSentComponent } from '../../../kit/mobile-not-sent/mobile-not-sent';
import { MobilePageComponent } from '../../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../../kit/mobile-state/mobile-state';
import { DecideOutboxService } from '../../../services/decide-outbox.service';
import { MobileConnectionService } from '../../../services/mobile-connection.service';
import { MobileRouteService } from '../../../services/mobile-route.service';
import { DecideCardLinkComponent } from '../decide-card-link/decide-card-link';
import { DecideRowComponent } from '../decide-row/decide-row';
import { RESULTS_PATH } from '../models/decide-path';
import { KIND_ICONS, dueText, rowText } from '../models/decide-text';

/** Everything that waits for the person in one list, the most urgent first (AGT-5592). */
@Component({
  selector: 'app-mobile-decide-list',
  imports: [
    DecideCardLinkComponent, DecideRowComponent, MobileLinkDirective, MobileNotSentComponent, MobilePageComponent, MobileStateComponent,
    StatusIndicatorComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './decide-list.html',
  styleUrl: './decide-list.scss',
})
export class DecideListComponent {
  protected readonly cardKeyOf = cardKeyOf;
  protected readonly list = inject(DecideListService);
  protected readonly outbox = inject(DecideOutboxService);
  private readonly route = inject(MobileRouteService);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  protected readonly resultsPath = [RESULTS_PATH];
  private readonly order = computed(() => decideOrder(this.list.items(), Date.now()));
  protected readonly results = computed(() => this.order().results.length);
  protected readonly lead = computed(() => this.list.state() === 'ready' ? decideLead(this.order()) : null);
  /** The groups the person opened completely. */
  private readonly opened = signal<ReadonlySet<string>>(new Set());
  protected readonly groups = computed(() => this.order().groups.map(group => {
    const items = this.opened().has(group.id) ? group.items : group.items.slice(0, SHOWN_FIRST);
    return { ...group, items, more: group.items.length - items.length };
  }));
  /** The round over the most important questions, or the rest of a stopped one. A single question needs none. */
  protected readonly round = computed(() => {
    const stopped = this.list.round();
    if (stopped) return { size: stopped.size, action: 'Continue', text: `${stopped.left} of ${stopped.size} left. ${effortText(stopped.left)}.` };
    const size = Math.min(SHOWN_FIRST, orderedItems(this.order()).length);
    return size < 2 ? null : { size, action: 'Start', text: `${effortText(size)}. You can stop at any time.` };
  });

  constructor() {
    inject(MobileConnectionService).describe(this.list.pageState);
    void this.list.load();
    inject(DestroyRef).onDestroy(() => this.list.openedAnswered.set(false));
  }

  protected icon(item: DecideItem): string {
    return KIND_ICONS[kindName(item)];
  }

  protected step(answer: DecideAnswered): (typeof DECISION_STEPS)[number] {
    return DECISION_STEPS[decisionStepIndex(answer.step)];
  }

  protected text(item: DecideItem): string {
    return rowText(item, Date.now());
  }

  protected due(item: DecideItem): string | null {
    return dueText(item, new Date());
  }

  protected start(): void {
    const first = this.list.startRound();
    if (first) this.route.open('decide', [first]);
  }

  /** The button goes away, so the focus moves to the first item it brought. */
  protected showMore(group: DecideOrderGroup): void {
    this.opened.update(opened => new Set(opened).add(group.id));
    afterNextRender(() => this.host.nativeElement
      .querySelectorAll<HTMLElement>(`[data-group="${group.id}"] [data-testid="decide-item"] :is(h2, h3) a`)[SHOWN_FIRST]?.focus(), { injector: this.injector });
  }
}
