import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { CARD_STEPS } from '../../models/card-steps';
import { age } from '../../models/moment';
import { phoneAddress } from '../../models/mobile-entry';
import { MobileConnectionService } from '../../services/mobile-connection.service';
import { MobileLinkDirective } from '../../kit/mobile-link/mobile-link';
import { MobilePageComponent } from '../../kit/mobile-page/mobile-page';
import { MobileStateComponent } from '../../kit/mobile-state/mobile-state';
import { MobileNowSheetComponent } from './components/now-sheet/now-sheet';
import type { NowRunningCard } from './models/now.model';
import { dayViews, providerName, recoveryLine, resetLine, reviewLine, versionLine, workLine } from './models/now-text';
import { MobileNowService } from './services/mobile-now.service';

/**
 * The Now page of the phone view (AGT-5398): the state in one sentence, three
 * numbers, the last seven days, running work, the last version and the
 * subscriptions. It only shows; nothing here starts or stops work.
 */
@Component({
  selector: 'app-mobile-now-page',
  imports: [MobileLinkDirective, MobilePageComponent, MobileStateComponent, MobileNowSheetComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './now.html',
  styleUrl: './now.scss',
})
export class MobileNowPageComponent {
  private readonly now = inject(MobileNowService);

  protected readonly response = this.now.response;
  protected readonly failed = this.now.failed;
  protected readonly fromCopy = this.now.fromCopy;
  private readonly connection = inject(MobileConnectionService);
  protected readonly offline = this.connection.offline;
  protected readonly clock = this.now.clock;
  protected readonly age = computed(() => age(this.now.ageMs()));
  protected readonly problems = computed(() => (this.response()?.health?.problems ?? [])
    .map(problem => ({ ...problem, target: phoneAddress(problem.target) })));
  /** A missing check means nobody knows, so the page does not say that everything runs. */
  protected readonly checksMissing = computed(() => this.response()?.unavailable.includes('health') ?? false);

  protected readonly days = computed(() => dayViews(this.response()?.days ?? []));
  private readonly chosenDay = signal<string | null>(null);
  protected readonly shownDay = computed(() => this.days().find(day => day.date === this.chosenDay()) ?? null);

  protected readonly running = computed(() => (this.response()?.running ?? []).map(card => ({
    card, line: workLine(card), done: CARD_STEPS.indexOf(card.step) + 1,
  })));
  protected readonly moreRunning = computed(() => (this.response()?.counts?.running ?? 0) - this.running().length);
  protected readonly segments = [1, 2, 3, 4];

  protected readonly review = computed(() => reviewLine(this.response()?.counts?.inReview ?? null));
  /** Null hides the row: a person without access to the installation has no recoveries to see. */
  protected readonly recovery = computed(() => {
    const response = this.response();
    const recoveries = response?.recoveries ?? null;
    return recoveries === null && !response?.unavailable.includes('recoveries') ? null : recoveryLine(recoveries);
  });

  protected readonly version = computed(() => {
    const response = this.response();
    return response?.version
      ? { ...response.version, line: versionLine(response.version, new Date(this.clock()), response.timeZone) } : null;
  });
  protected readonly subscriptions = computed(() => (this.response()?.subscriptions ?? []).map(row => ({
    ...row, name: providerName(row.provider), reset: resetLine(row, new Date(this.clock()), this.response()!.timeZone),
  })));

  /** The card of the open sheet; it stays when the card leaves the list meanwhile. */
  protected readonly card = signal<NowRunningCard | null>(null);
  protected readonly sheetOpen = signal(false);

  constructor() {
    this.connection.describe(this.now.pageState);
    this.connection.onReturn(() => this.now.refresh());
    inject(DestroyRef).onDestroy(this.now.watch());
    effect(() => {
      const key = untracked(this.card)?.key;
      const current = this.response()?.running?.find(card => card.key === key);
      if (current) this.card.set(current);
    });
  }

  protected toggleDay(date: string): void {
    this.chosenDay.update(chosen => chosen === date ? null : date);
  }

  protected openCard(card: NowRunningCard): void {
    this.card.set(card);
    this.sheetOpen.set(true);
  }

  protected retry(): void {
    this.now.refresh();
  }
}
