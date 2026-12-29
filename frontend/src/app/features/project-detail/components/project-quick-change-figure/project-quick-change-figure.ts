import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { Subscription } from 'rxjs';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { QuickChangeFigureDataService } from '../../services/quick-change-figure-data.service';
import type { DeployPanel } from '../../state/deploy-area.model';
import { intoPanel } from '../../state/deploy-area-reads';
import type { QuickChangeFigureView, QuickChangeTargetFigure } from '../../state/quick-change-figure.model';

function state(target: QuickChangeTargetFigure, goal: number): { tone: StatusTone; label: string } | null {
  if (target.waiting > 0) return { tone: 'warning', label: 'Waits for the full check' };
  if (target.percent === null) return null;
  return target.percent < goal ? { tone: 'warning', label: 'Below the goal' }
    : { tone: 'success', label: 'Meets the goal' };
}

function changes(target: QuickChangeTargetFigure): string {
  const open = target.open === 0 ? 'No open change' : `${target.open} open ${target.open === 1 ? 'change' : 'changes'}`;
  return target.waiting === 0 ? open : `${open}, ${target.waiting} ${target.waiting === 1 ? 'waits' : 'wait'}`;
}

/**
 * How sure it is that the live version of each target has no fault the full
 * check would find (AGT-5585). It loads itself again when the area's clock
 * advances, and shows nothing for a project without quick changes.
 */
@Component({
  selector: 'app-project-quick-change-figure',
  standalone: true,
  imports: [DatePipe, StatusIndicatorComponent],
  templateUrl: './project-quick-change-figure.html',
  styleUrl: './project-quick-change-figure.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProjectQuickChangeFigureComponent {
  private readonly data = inject(QuickChangeFigureDataService);
  private read = new Subscription();
  private shownProject: string | null = null;

  readonly project = input.required<string>();
  readonly now = input.required<number>();

  protected readonly panel = signal<DeployPanel<QuickChangeFigureView>>({ status: 'loading' });
  protected readonly view = computed(() => {
    const panel = this.panel();
    return panel.status === 'ready' && panel.value.targets.length > 0 ? panel.value : null;
  });
  protected readonly rows = computed(() => {
    const view = this.view();
    return (view?.targets ?? []).map(target => ({ ...target, state: state(target, view!.goal), changes: changes(target) }));
  });

  /** What the figure rests on when that is less than 60 days of measured changes. */
  protected readonly basis = computed(() => {
    const rate = this.view()?.rate;
    const days = rate?.coveredDays;
    return [rate?.estimate ? 'estimate' : '', days ? `test runs of ${days} ${days === 1 ? 'day' : 'days'}` : '']
      .filter(Boolean).join(', ');
  });

  /** The period the fault rate is counted over, after the words "the last". */
  protected readonly period = computed(() => {
    const days = this.view()?.rate?.coveredDays ?? 60;
    return days === 1 ? 'day' : `${days} days`;
  });

  constructor() {
    effect(() => {
      const project = this.project();
      this.now();
      untracked(() => this.load(project));
    });
    inject(DestroyRef).onDestroy(() => this.read.unsubscribe());
  }

  private load(project: string): void {
    const keepShown = project === this.shownProject;
    if (!keepShown) this.panel.set({ status: 'loading' });
    this.shownProject = project;
    this.read.unsubscribe();
    this.read = this.data.view(project).subscribe(intoPanel(this.panel, keepShown));
  }
}
