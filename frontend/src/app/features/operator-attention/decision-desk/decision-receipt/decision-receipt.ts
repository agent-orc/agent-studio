import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, inject, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { finalize } from 'rxjs';
import { DecisionProofStepComponent } from '../decision-proof-step/decision-proof-step';
import { deliveryActionLabels, type DecisionLink } from '../decision-detail';
import { DecisionActionService, decisionError, receiptEffect, receiptStatus, receiptUrl, type DecisionReceiptEntry } from '../decision-action.service';

@Component({
  selector: 'app-decision-receipt',
  imports: [DatePipe, NgTemplateOutlet, DecisionProofStepComponent, StatusIndicatorComponent],
  templateUrl: './decision-receipt.html',
  styleUrl: './decision-receipt.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionReceiptComponent {
  readonly entry = input.required<DecisionReceiptEntry>();
  readonly linkTemplate = input.required<TemplateRef<{ $implicit: DecisionLink; label?: string }>>();
  readonly refreshRequested = output<void>();
  readonly receipt = computed(() => this.entry().receipt);
  readonly actionLabel = computed(() => deliveryActionLabels[this.receipt().intent.action]);
  readonly status = computed(() => receiptStatus(this.receipt()));
  readonly apiUrl = computed(() => receiptUrl(this.receipt().intent.project, this.receipt().id));
  readonly reopenUrl = computed(() => {
    const params = new URLSearchParams({ decisionProject: this.receipt().intent.project, decisionReceipt: this.receipt().id });
    return '?' + params.toString() + '#/decision-desk';
  });
  readonly effectLabel = receiptEffect;
  readonly errorText = decisionError;

  private readonly actions = inject(DecisionActionService);
  readonly busy = signal(false);
  readonly refreshError = signal<string | null>(null);

  refresh(): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.refreshError.set(null);
    const { id, intent } = this.receipt();
    this.actions.read(intent.project, id).pipe(finalize(() => this.busy.set(false))).subscribe({
      next: () => this.refreshRequested.emit(),
      error: error => this.refreshError.set(decisionError(error, 'Could not refresh the receipt.')),
    });
  }
}
