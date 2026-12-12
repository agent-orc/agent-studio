import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { decisionChoice, type DecisionRecord } from '../decision-record';

@Component({
  selector: 'app-decision-summary',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe],
  templateUrl: './decision-summary.component.html',
  styleUrl: './decision-summary.component.scss',
})
export class DecisionSummaryComponent {
  readonly record = input.required<DecisionRecord>();
  readonly choice = computed(() => decisionChoice(this.record()));
  readonly deciders = computed(() => [...new Set(this.record().deciders.map(person =>
    [person.identity + (person.shadow ? ' (shadow)' : ''), person.model, person.thinkingLevel]
      .filter(Boolean).join(' · ')))].join(', '));
}
