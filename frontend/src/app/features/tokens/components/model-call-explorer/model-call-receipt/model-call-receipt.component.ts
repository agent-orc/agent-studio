import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { CallDetail, callLabel } from '../model-call-explorer.models';

@Component({
  selector: 'app-model-call-receipt',
  imports: [DatePipe, DecimalPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './model-call-receipt.component.html',
  styleUrl: '../model-call-explorer.component.scss',
})
export class ModelCallReceiptComponent {
  readonly detail = input.required<CallDetail>();
  readonly useRound = output<string>();
  readonly provenance = computed(() => this.detail().liveSource?.provenance ?? this.detail().oneShotSource?.codingProvenance);
  readonly trigger = computed(() => {
    const provenance = this.provenance();
    return provenance?.trigger.cause === 'TechnicalRetry' ? provenance.parentTrigger : provenance?.trigger;
  });
  readonly linkedRound = computed(() => {
    const trigger = this.trigger();
    return !!trigger?.decisionId && !!trigger.round && ['BlockingFinding', 'Concern'].includes(trigger.cause);
  });
  readonly label = callLabel;
}
