import { ChangeDetectionStrategy, Component, computed, effect, inject, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DecideListService } from '../../../decide';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobilePicturesComponent } from '../../kit/mobile-pictures/mobile-pictures';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { MobileStepsComponent } from '../../kit/mobile-steps/mobile-steps';
import { CARD_STEPS, stepsBegun } from '../../models/card-steps';
import { mobileRoutePath } from '../../models/mobile-route';
import { age } from '../../models/moment';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileRouteService } from '../../services/mobile-route.service';
import { liveLine, morePictures, moreQuestions, progress, resultText, shownState, stateView, waitingItems } from './models/card-text';
import { CardBriefService } from './services/card-brief.service';

/**
 * One card on the phone, `#/m/card/<key>` (AGT-5587): what it is about, how far
 * it is and what comes next. It only shows; changing the card stays in the full Studio.
 */
@Component({
  selector: 'app-mobile-card-page',
  imports: [
    MobileLinkDirective, MobilePageComponent, MobilePicturesComponent, MobileStateComponent, MobileStepsComponent, StatusIndicatorComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card.html',
  styleUrl: './card.scss',
  providers: [CardBriefService],
})
export class MobileCardPageComponent {
  private readonly brief = inject(CardBriefService);
  private readonly decide = inject(DecideListService);
  private readonly connection = inject(MobileConnectionService);
  protected readonly route = inject(MobileRouteService);

  /** Null for a moment while the phone view shows another page. */
  private readonly key = computed(() => this.route.page() === 'card' ? this.route.subPath()[0] ?? null : null);
  protected readonly card = this.brief.response;
  protected readonly failed = this.brief.failed;
  protected readonly fromCopy = this.brief.fromCopy;
  protected readonly offline = this.connection.offline;
  protected readonly segments = CARD_STEPS;
  protected readonly age = computed(() => age(this.brief.ageMs()));
  protected readonly missing = computed(() => this.brief.refused() ? 'empty' : !this.failed() ? 'loading' : this.offline() ? 'offline' : 'error');

  private readonly waiting = computed(() => waitingItems(this.decide.items(), this.card()?.key ?? this.key() ?? ''));
  protected readonly view = computed(() => {
    const card = this.card();
    if (!card) return null;
    const now = new Date(this.brief.clock());
    const waiting = this.waiting();
    return {
      card,
      state: shownState(card, waiting),
      question: waiting[0] ?? null,
      questionAddress: waiting[0] ? '#' + mobileRoutePath({ page: 'decide', subPath: [waiting[0].occurrenceId] }) : null,
      moreQuestions: moreQuestions(waiting),
      steps: progress(card, now),
      begun: stepsBegun(card.steps),
      stepsMissing: card.unavailable.includes('steps'),
      waitsMissing: card.unavailable.includes('waitsFor'),
      waitsFor: card.waitsFor.map(wait => ({ ...wait, state: wait.state ? stateView(wait.state) : null })),
      result: resultText(card),
      pictures: card.pictures.map((href, index) => ({ href, name: `Result picture ${index + 1}` })),
      morePictures: morePictures(card),
      version: card.version ? { name: card.version.name, line: liveLine(card.version, now, card.timeZone) } : null,
      address: `#/tasks/${encodeURIComponent(card.key)}`,
    };
  });

  constructor() {
    this.connection.describe(this.brief.pageState);
    this.connection.onReturn(() => { if (untracked(this.key)) this.brief.refresh(); });
    // A question may have come or gone since the list was read.
    void this.decide.load();
    effect(onCleanup => {
      const key = this.key();
      if (key) onCleanup(untracked(() => this.brief.show(key)));
    });
  }

  /** The answer belongs to this card alone, so an earlier walk through the list does not go on behind it. */
  protected openQuestion(event: MouseEvent, occurrenceId: string): void {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    this.decide.walk.set([occurrenceId]);
    this.route.open('decide', [occurrenceId]);
  }

  protected retry(): void {
    this.brief.refresh();
  }
}
