import { DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, input, output } from '@angular/core';
import { evidenceValue, type DecisionDelivery, type DecisionLink } from '../decision-desk/decision-detail';
import { DecisionCommitFilesComponent } from '../decision-commit-files/decision-commit-files';
import { TechnicalDetailsComponent } from '../../../components/technical-details/technical-details';
import { DecisionListCountComponent } from '../decision-list-count/decision-list-count';

@Component({
  selector: 'app-decision-detail',
  standalone: true,
  imports: [DatePipe, DecimalPipe, DecisionCommitFilesComponent, DecisionListCountComponent, NgTemplateOutlet, TechnicalDetailsComponent],
  templateUrl: './decision-detail.html',
  styleUrl: './decision-detail.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionDetailComponent {
  readonly delivery = input.required<DecisionDelivery>();
  readonly linkTemplate = input.required<TemplateRef<{ $implicit: DecisionLink; label?: string }>>();
  readonly loadingAll = input(false);
  readonly allRequested = output<void>();
  readonly otherReviews = computed(() => {
    const delivery = this.delivery();
    const current = evidenceValue(delivery.currentReview);
    return delivery.review.attempts.filter(attempt =>
      attempt.plane !== current?.plane || attempt.attemptId !== current?.attemptId);
  });
  readonly value = evidenceValue;
}
