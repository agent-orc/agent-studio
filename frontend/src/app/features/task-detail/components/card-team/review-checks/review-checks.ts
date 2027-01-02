import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, input, output, signal, viewChild } from '@angular/core';
import { STATUS_TONE_ICONS } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { CardReviewRound } from '../../../../../models/card-team.model';
import { CHECK_STATES, MISSING, TOPICS, roundText } from '../card-team-text';

const SHOWN = 6;

/** Which aspect every review round checked, and with which result (AGT-5870). */
@Component({
  selector: 'app-review-checks',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, StudioIconComponent],
  templateUrl: './review-checks.html',
  styleUrl: './review-checks.scss',
})
export class ReviewChecksComponent {
  /** Oldest first. */
  readonly rounds = input.required<readonly CardReviewRound[]>();
  /** The attempt the panel below describes. */
  readonly selected = input<string | null>(null);
  readonly chosen = output<string>();

  protected readonly missing = MISSING;
  protected readonly legend = CHECK_STATES;
  protected readonly icons = STATUS_TONE_ICONS;
  protected readonly all = signal(false);
  protected readonly hidden = computed(() => this.all() ? 0 : Math.max(0, this.rounds().length - SHOWN));
  protected readonly shown = computed(() => this.rounds().slice(this.hidden()));
  private readonly scroller = viewChild<ElementRef<HTMLElement>>('scroller');
  private readonly newest = computed(() => this.rounds().at(-1)?.attemptId);
  /** On a narrow page the newest round stands in view first; the older ones are to its left. */
  private readonly showNewest = afterRenderEffect(() => {
    this.newest();
    const element = this.scroller()?.nativeElement;
    if (element) element.scrollLeft = element.scrollWidth;
  });
  protected readonly rows = computed(() => TOPICS.map(({ topic, label }) => ({
    topic, label, cells: this.shown().map(round => {
      const aspect = round.aspects.find(item => item.topic === topic);
      return { attemptId: round.attemptId, state: aspect?.state ? roundText(aspect.state) : null };
    }),
  })));
}
