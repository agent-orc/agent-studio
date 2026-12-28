import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ImprovementCard } from '../../models/improvements.model';
import { dayLabel, targetText } from '../improvements-page/improvements-format';
import { ResultBarsComponent } from '../result-bars/result-bars';
import { causeAndProposal, decisionBadge, resultBars } from './improvement-way-steps';

/**
 * The way of one improvement in six steps (AGT-5598): Fault, Cause, Proposal,
 * Trial, Result, Standard. A step without data says "Not recorded".
 */
@Component({
  selector: 'app-improvement-way',
  imports: [ResultBarsComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './improvement-way.component.html',
  styleUrl: './improvement-way.component.scss',
})
export class ImprovementWayComponent {
  readonly card = input.required<ImprovementCard>();

  protected readonly fault = computed(() => targetText(this.card()));
  protected readonly story = computed(() => causeAndProposal(this.card().summary));
  protected readonly live = computed(() => {
    const since = this.card().liveSince;
    return since ? `Live since ${dayLabel(since)}` : null;
  });
  protected readonly bars = computed(() => resultBars(this.card().beforeMinutesPerCard, this.card().afterMinutesPerCard));
  protected readonly decision = computed(() => decisionBadge(this.card().lesson));

  /** The folders of a path, each with its slash, so that a long path breaks between them. */
  protected pathParts(path: string): readonly string[] {
    return path.split(/(?<=\/)/);
  }

  protected href(key: string): string {
    return `#/tasks/${encodeURIComponent(key)}`;
  }
}
