import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription, type Observable } from 'rxjs';
import { StatusIndicatorComponent, type StatusTone } from '../../../../components/status-indicator/status-indicator.component';
import { BetaReleaseDataService } from '../../services/beta-release-data.service';
import { serverMessage } from '../../services/project-deploy-data.service';
import type { BetaReleaseDecision, BetaReleaseView } from '../../state/beta-release.model';
import type { DeployPanel } from '../../state/deploy-area.model';
import { intoPanel } from '../../state/deploy-area-reads';

const STATES: Readonly<Record<BetaReleaseView['state'], { tone: StatusTone; label: string }>> = {
  ready: { tone: 'success', label: 'Ready for Master' },
  'not-ready': { tone: 'neutral', label: 'Not ready' },
  releasing: { tone: 'running', label: 'Going to Master' },
  'in-master': { tone: 'success', label: 'In Master' },
};

const ANSWERS: Readonly<Record<BetaReleaseDecision['status'], string>> = {
  asked: 'Waiting for the answer',
  release: 'Release',
  wait: 'Wait',
  owner: 'No answer. The Owner decides.',
};

/**
 * The step from Beta to Master in the Deploy overview (AGT-5572). It loads
 * itself again when the area's clock advances, and shows nothing for a project
 * without a Beta and a Master. The server says what the person may do.
 */
@Component({
  selector: 'app-project-beta-release',
  standalone: true,
  imports: [StatusIndicatorComponent],
  templateUrl: './project-beta-release.html',
  styleUrl: './project-beta-release.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProjectBetaReleaseComponent {
  private readonly data = inject(BetaReleaseDataService);
  private readonly destroyRef = inject(DestroyRef);
  private read = new Subscription();
  private shownProject: string | null = null;

  readonly project = input.required<string>();
  readonly now = input.required<number>();
  /** A release was queued, so the other parts of the area changed as well. */
  readonly released = output<void>();

  protected readonly panel = signal<DeployPanel<BetaReleaseView>>({ status: 'loading' });
  protected readonly busy = signal<'release' | 'hold' | null>(null);
  protected readonly error = signal('');
  protected readonly view = computed(() => {
    const panel = this.panel();
    return panel.status === 'ready' ? panel.value : null;
  });
  protected readonly status = computed(() => {
    const view = this.view();
    if (!view) return null;
    return view.held && (view.state === 'ready' || view.state === 'not-ready')
      ? { tone: 'warning' as const, label: 'On hold' } : STATES[view.state];
  });

  constructor() {
    effect(() => {
      const project = this.project();
      this.now();
      untracked(() => this.load(project));
    });
    this.destroyRef.onDestroy(() => this.read.unsubscribe());
  }

  protected answer(decision: BetaReleaseDecision): string { return ANSWERS[decision.status]; }
  protected decisionHref(id: string): string { return `#/decisions/${encodeURIComponent(id)}`; }

  protected release(releaseId: string): void {
    this.act('release', this.data.release(this.project(), releaseId), 'The version could not be released.',
      () => this.released.emit());
  }

  protected hold(held: boolean): void {
    this.act('hold', this.data.hold(this.project(), held),
      held ? 'The hold could not be set.' : 'The hold could not be removed.');
  }

  private act(kind: 'release' | 'hold', request: Observable<unknown>, failure: string, done?: () => void): void {
    if (this.busy()) return;
    const project = this.project();
    this.busy.set(kind);
    this.error.set('');
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => {
        this.busy.set(null);
        if (this.project() !== project) return;
        this.load(project);
        done?.();
      },
      error: (error: unknown) => {
        this.busy.set(null);
        if (this.project() !== project) return;
        this.error.set(serverMessage(error) ?? failure);
        // A refusal usually means that the state changed, so show the new one.
        this.load(project);
      },
    });
  }

  private load(project: string): void {
    const keepShown = project === this.shownProject;
    if (!keepShown) {
      this.panel.set({ status: 'loading' });
      this.error.set('');
    }
    this.shownProject = project;
    this.read.unsubscribe();
    this.read = this.data.view(project).subscribe(intoPanel(this.panel, keepShown));
  }
}
