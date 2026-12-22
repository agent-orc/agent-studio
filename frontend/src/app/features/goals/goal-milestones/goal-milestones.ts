import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { GoalMilestone, GoalMilestoneForecast } from '../../../models/project-goals.model';
import { criteriaDone, milestoneStatePresentation, milestonesByDue } from '../goal-page.model';

/**
 * U2 of the goal page (AGT-5288): the milestones of an Outcome on a dated
 * track by due date, each with its display state and criteria done of total.
 * A milestone discloses its criteria and its moves with their reasons (DR-12).
 */
@Component({
  selector: 'app-goal-milestones',
  imports: [DatePipe, DisclosureMarkerComponent, StatusIndicatorComponent],
  templateUrl: './goal-milestones.html',
  styleUrl: './goal-milestones.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalMilestonesComponent {
  readonly milestones = input.required<readonly GoalMilestone[]>();
  /** The status route's forecast of the next planned milestone, when computed. */
  readonly forecast = input<GoalMilestoneForecast | null>(null);
  readonly goalKey = input.required<string>();

  readonly ordered = computed(() => milestonesByDue(this.milestones()));
  readonly reached = computed(() => this.ordered().filter(milestone => milestone.state === 'reached').length);
  readonly expandedId = signal<string | null>(null);
  readonly expanded = computed(() => this.ordered().find(milestone => milestone.id === this.expandedId()) ?? null);
  readonly criteriaDone = criteriaDone;
  readonly state = milestoneStatePresentation;

  toggle(id: string): void {
    this.expandedId.update(current => current === id ? null : id);
  }

  detailId(id: string): string {
    return `goal-${this.goalKey()}-milestone-${id}-detail`;
  }

  forecastFor(milestone: GoalMilestone): GoalMilestoneForecast | null {
    const forecast = this.forecast();
    return forecast?.milestoneId === milestone.id && forecast.forecastDate ? forecast : null;
  }
}
