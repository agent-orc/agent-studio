import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { handoverOfferEvent, handoverReply } from '../../../../orchestrator';
import { writtenSoFar, type RoundAsk } from '../../models/round-ask';
import type { SourceContext } from '../../models/round-page';
import { counted } from '../../models/round-text';
import { RoundAskService } from '../../services/round-ask.service';
import { RoundTextMarksComponent } from '../round-text-marks/round-text-marks';

/** Steps that stay in sight while the member works; the others open on request. */
const STEPS_IN_SIGHT = 3;

/** One question with its answer: the steps and the text as they arrive, then the mark. */
@Component({
  selector: 'app-round-ask-item',
  imports: [DisclosureMarkerComponent, MarkdownViewComponent, RoundTextMarksComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './round-ask-item.html',
  styleUrl: './round-ask-item.scss',
})
export class RoundAskItemComponent {
  protected readonly service = inject(RoundAskService);

  readonly ask = input.required<RoundAsk>();
  /** No later question was asked, so a proposed handover still counts. */
  readonly last = input.required<boolean>();
  readonly context = input.required<SourceContext>();
  readonly goOn = output<{ text: string; turnId: string }>();

  protected readonly turn = computed(() => this.service.live(this.ask()));
  protected readonly text = computed(() => this.ask().reply?.text || writtenSoFar(this.turn()));
  protected readonly mark = computed(() => this.ask().reply?.mark ?? null);
  /** The member that answered, when it is not the one of the page. */
  protected readonly answeredBy = computed(() => {
    const { reply, member } = this.ask();
    return reply?.memberInstanceId && reply.memberInstanceId !== member.id ? reply.memberName ?? reply.memberHandle ?? 'another member' : null;
  });
  protected readonly sources = computed<SourceContext>(() => ({ ...this.context(), memberId: this.ask().reply?.memberInstanceId ?? this.context().memberId }));

  protected readonly allSteps = signal(false);
  private readonly steps = computed(() => this.turn()?.steps ?? []);
  protected readonly shownSteps = computed(() => this.allSteps() ? this.steps() : this.ask().state === 'running' ? this.steps().slice(-STEPS_IN_SIGHT) : []);
  /** The number of steps while some of them are out of sight or were opened. */
  protected readonly stepsLabel = computed(() => {
    const count = this.steps().length;
    return this.allSteps() || count > this.shownSteps().length ? counted(count, 'step', 'steps') : null;
  });

  protected readonly offer = computed(() => {
    const { reply, state } = this.ask();
    return reply && state === 'answered' && this.last() ? handoverOfferEvent(reply, [], { source: reply.id, start: 1, end: 1 }) : null;
  });

  protected takeOffer(): void {
    const offer = this.offer();
    const reply = this.ask().reply;
    const next = offer && reply && handoverReply([reply], { id: offer.id, optionId: offer.options[0].id });
    if (next) this.goOn.emit({ text: next.message.text, turnId: next.handover.turnId });
  }
}
