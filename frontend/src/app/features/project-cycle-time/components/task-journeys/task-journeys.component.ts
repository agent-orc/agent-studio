import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { FilterSelectComponent, type FilterSelectOption } from '../../../../components/filter-select/filter-select.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { laneName } from '../../../../models/lane-presentation';
import { TaskState } from '../../../../models/task.model';
import type { ProjectCycleTimeResponse } from '../../models/project-cycle-time.model';
import { formatDuration } from '../project-cycle-time-panel/cycle-time-format';
import { NO_MODEL, journeyModel, journeyStages, matchesPath, summarizeJourneys, type JourneyMetric, type JourneyPath } from './journey-statistics';

type JourneyScale = 'linear' | 'log';
type ChangePeriod = 'all' | 'before' | 'after';

@Component({
  selector: 'app-task-journeys',
  imports: [AppTooltipDirective, DisclosureMarkerComponent, FilterSelectComponent, SegmentedControlComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './task-journeys.component.html',
  styleUrl: './task-journeys.component.scss',
})
export class TaskJourneysComponent {
  readonly data = input.required<ProjectCycleTimeResponse>();
  /** Chosen Project and Model filters; `''` is all. A choice the data no longer holds counts as all. */
  readonly project = signal('');
  readonly model = signal('');
  readonly metric = signal<JourneyMetric>('lead');
  readonly path = signal<JourneyPath>('all');
  readonly period = signal<ChangePeriod>('all');
  readonly scale = signal<JourneyScale>('linear');
  readonly changeDate = signal('');
  readonly comparing = signal(false);

  readonly metrics = [
    { value: 'lead', label: 'Lead time' },
    { value: 'active', label: 'Active' },
    { value: 'wait', label: 'Wait' },
    { value: 'efficiency', label: 'Flow efficiency' },
  ] as const;
  readonly paths = [
    { value: 'all', label: 'All' },
    { value: 'first', label: '1-pass' },
    { value: 'loops', label: 'Loops' },
    { value: 'escalated', label: laneName(TaskState.Escalated) },
  ] as const;
  readonly scales = [{ value: 'linear', label: 'Linear' }, { value: 'log', label: 'Log' }] as const;
  readonly periods = [
    { value: 'all', label: 'All dates' },
    { value: 'before', label: 'Before' },
    { value: 'after', label: 'On or after' },
  ] as const;

  readonly metricLabel = computed(() => this.metrics.find(option => option.value === this.metric())?.label);
  /** Projects of the rows; a single-project read names its own project. */
  readonly projectOptions = computed<FilterSelectOption[]>(() => distinctOptions(this.data().tasks.map(task => this.rowProject(task)))
    .map(project => ({ value: project, label: project })));
  readonly modelOptions = computed<FilterSelectOption[]>(() => distinctOptions(this.data().tasks.map(journeyModel))
    .map(model => ({ value: model, label: model === NO_MODEL ? 'No model recorded' : model })));
  readonly activeProject = computed(() => this.projectOptions().some(option => option.value === this.project()) ? this.project() : '');
  readonly activeModel = computed(() => this.modelOptions().some(option => option.value === this.model()) ? this.model() : '');
  private readonly filtered = computed(() => {
    const project = this.activeProject();
    const model = this.activeModel();
    return this.data().tasks.filter(task => (!project || this.rowProject(task) === project)
      && (!model || journeyModel(task) === model));
  });
  private readonly pathCohort = computed(() => this.filtered().filter(task => matchesPath(task, this.path())));
  private readonly periodsByDate = computed(() => {
    const cutoff = Date.parse(this.changeDate());
    const before = this.pathCohort().filter(task => Date.parse(task.completedAt) < cutoff);
    const after = this.pathCohort().filter(task => Date.parse(task.completedAt) >= cutoff);
    return { before, after };
  });
  readonly cohort = computed(() => {
    const period = this.period();
    return period === 'all' || !this.changeDate() ? this.pathCohort() : this.periodsByDate()[period];
  });
  readonly kpis = computed(() => {
    const { metric, efficiency, count, loops, escalations, recordedPaths } = summarizeJourneys(this.cohort(), this.metric());
    return {
      count,
      loops,
      escalations,
      recordedPaths,
      median: this.metricText(metric?.median),
      mean: this.metricText(metric?.mean),
      measured: metric?.count ?? 0,
      iqr: metric ? `${this.metricText(metric.p25)}–${this.metricText(metric.p75)}` : '–',
      p90: this.metricText(metric?.p90),
      p95: this.metricText(metric?.p95),
      efficiency: this.percent(efficiency?.median),
    };
  });
  readonly comparison = computed(() => {
    if (!this.comparing() || !this.changeDate()) return [];
    const { before, after } = this.periodsByDate();
    return [
      { label: 'Before', cohort: before },
      { label: 'On or after', cohort: after },
    ].map(({ label, cohort }) => {
      const { count, metric } = summarizeJourneys(cohort, this.metric());
      return { label, count, measured: metric?.count ?? 0, median: this.metricText(metric?.median), p90: this.metricText(metric?.p90) };
    });
  });
  readonly stages = computed(() => journeyStages(this.data(), this.cohort()));
  readonly sumOfMedians = computed(() => this.stages().reduce((sum, stage) => sum + stage.median, 0));
  private readonly axisMax = computed(() => this.stages().reduce((max, stage) => Math.max(max, stage.p90), 1));
  readonly chartRows = computed(() => this.stages().map(stage => ({
    ...stage,
    from: this.position(stage.p10),
    span: this.position(stage.p90) - this.position(stage.p10),
    boxStart: this.position(stage.p25),
    boxWidth: this.position(stage.p75) - this.position(stage.p25),
    middle: this.position(stage.median),
    accessibleQuantiles: [
      `P10 ${this.duration(stage.p10)}`,
      `P25 ${this.duration(stage.p25)}`,
      `median ${this.duration(stage.median)}`,
      `P75 ${this.duration(stage.p75)}`,
      `P90 ${this.duration(stage.p90)}`,
    ].join(', '),
    share: 100 * stage.median / this.sumOfMedians(),
  })));
  readonly ticks = computed(() => {
    const max = this.axisMax();
    return [0, 0.25, 0.5, 0.75, 1].map(fraction => this.scale() === 'log'
      ? 60 * Math.expm1(fraction * Math.log1p(max / 60))
      : fraction * max);
  });

  private rowProject(task: { projectName?: string }): string {
    return task.projectName ?? this.data().project;
  }

  setChangeDate(date: string): void {
    this.changeDate.set(date);
    if (!date) this.period.set('all');
  }

  private position(seconds: number): number {
    const max = this.axisMax();
    return this.scale() === 'log'
      ? 100 * Math.log1p(seconds / 60) / Math.log1p(max / 60)
      : 100 * seconds / max;
  }

  duration(seconds: number | null | undefined): string {
    return formatDuration(seconds) ?? '–';
  }

  metricText(value: number | undefined): string {
    return this.metric() === 'efficiency' ? this.percent(value) : this.duration(value);
  }

  percent(value: number | null | undefined): string {
    return value == null ? '–' : `${Number(value.toFixed(1))}%`;
  }
}

function distinctOptions(values: readonly string[]): string[] {
  return [...new Set(values)].sort((a, b) => a.localeCompare(b));
}
