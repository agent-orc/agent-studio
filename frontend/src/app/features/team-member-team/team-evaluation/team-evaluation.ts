import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient } from '@angular/common/http';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { editorMemberMessage } from '../team-editor.model';
import {
  ASSESSMENT_TONES, DIRECTION_TONES, figureDirection, formatFigure, SUMMARY_FIGURES, teamEvaluationPath, versionLabel,
  type TeamEvaluation, type TeamEvaluationVersion, type TeamFigureDefinition, type TeamMonthChanges,
} from '../team-evaluation.model';

interface ComparisonRow {
  definition: TeamFigureDefinition;
  before: number | null;
  after: number | null;
  direction: ReturnType<typeof figureDirection>;
}

@Component({
  selector: 'app-team-evaluation',
  imports: [AppTooltipDirective, LoadingSurfaceComponent, StatusIndicatorComponent, DatePipe],
  templateUrl: './team-evaluation.html',
  styleUrl: './team-evaluation.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEvaluationComponent {
  private readonly http = inject(HttpClient);
  readonly scope = input.required<{ workspaceId: string; projectId: string | null }>();
  readonly scopeLabel = input.required<string>();
  readonly back = output<void>();
  readonly openEvaluation = output<string | null>();

  protected readonly evaluation = signal<TeamEvaluation | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal('');
  protected readonly selectedVersion = signal('');
  protected readonly comparedVersion = signal('');
  protected readonly seriesFigure = signal('q2-overrides');
  private readonly reloads = signal(0);

  protected readonly assessmentTones = ASSESSMENT_TONES;
  protected readonly directionTones = DIRECTION_TONES;
  protected readonly versionLabel = versionLabel;
  protected readonly format = formatFigure;
  protected readonly statusLabels = { good: 'Good', watch: 'Watch', bad: 'Bad' } as const;

  protected readonly measured = computed(() => this.evaluation()?.versions.filter(version => version.decisions > 0) ?? []);
  protected readonly selected = computed(() => this.find(this.selectedVersion()));
  protected readonly compared = computed(() => this.find(this.comparedVersion()));
  protected readonly rows = computed<ComparisonRow[]>(() => {
    const data = this.evaluation();
    const after = this.selected();
    const before = this.compared();
    if (!data || !after) return [];
    return data.definitions.map(definition => {
      const value = after.figures.find(cell => cell.figure === definition.id)?.value ?? null;
      const previous = before?.figures.find(cell => cell.figure === definition.id)?.value ?? null;
      return { definition, before: previous, after: value, direction: before ? figureDirection(definition, value, previous) : null };
    });
  });
  protected readonly tally = computed(() => {
    const rows = this.rows();
    return {
      better: rows.filter(row => row.direction === 'better').length,
      worse: rows.filter(row => row.direction === 'worse').length,
    };
  });
  protected readonly summary = computed(() => (this.evaluation()?.definitions ?? [])
    .filter(definition => SUMMARY_FIGURES.includes(definition.id)));
  protected readonly seriesDefinition = computed(() =>
    this.evaluation()?.definitions.find(definition => definition.id === this.seriesFigure()));
  protected readonly weeks = computed(() => {
    const data = this.evaluation();
    const versions = [this.compared(), this.selected()].filter((version): version is TeamEvaluationVersion => !!version);
    if (!data) return [];
    const points = data.series.filter(point => point.figure === this.seriesFigure()
      && versions.some(version => version.version === point.version));
    return [...new Set(points.map(point => point.week))].sort().map(week => ({
      week,
      values: versions.map(version => points.find(point => point.week === week && point.version === version.version) ?? null),
    }));
  });
  protected readonly latest = computed(() => this.evaluation()?.assessments[0] ?? null);

  constructor() {
    effect(onCleanup => {
      const scope = this.scope();
      this.reloads();
      this.loading.set(true);
      this.error.set('');
      const request = this.http.post<TeamEvaluation>(teamEvaluationPath(scope.workspaceId, scope.projectId), {}).subscribe({
        next: result => {
          this.evaluation.set(result);
          const measured = result.versions.filter(version => version.decisions > 0);
          const current = measured.find(version => version.current) ?? measured.at(-1);
          this.selectedVersion.set(current?.version ?? '');
          const index = current ? measured.indexOf(current) : -1;
          this.comparedVersion.set(index > 0 ? measured[index - 1].version : '');
          this.loading.set(false);
        },
        error: failure => {
          this.error.set(editorMemberMessage(failure, 'The team figures could not be loaded.'));
          this.loading.set(false);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void {
    this.reloads.update(count => count + 1);
  }

  protected cell(values: { figure: string; value: number | null }[], definition: TeamFigureDefinition): string {
    return formatFigure(definition, values.find(value => value.figure === definition.id)?.value);
  }

  protected capitalize(text: string): string {
    return text.charAt(0).toUpperCase() + text.slice(1);
  }

  /** AGT-4980: the outcomes of the month's changes in one line, such as "Better 2, Measuring 1". */
  protected outcomesLine(changes: TeamMonthChanges): string {
    return changes.outcomes.map(outcome => `${outcome.label} ${outcome.count}`).join(', ');
  }

  protected plain(value: number): string {
    return value.toLocaleString('en', { maximumFractionDigits: 2 });
  }

  private find(version: string): TeamEvaluationVersion | undefined {
    return this.evaluation()?.versions.find(entry => entry.version === version);
  }
}
