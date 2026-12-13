import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, computed, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { executionHostRoute } from '../../../models/remedy-action.model';
import { withRouteSegment } from '../../../core/navigation/url-hash.util';
import { RemedyNavigationService } from '../../../services/remedy-navigation.service';
import { PLACEMENT_COPY, placementLanguage, type PlacementCopyKey } from './work-placement.copy';

export const WORK_TYPES = ['coding', 'review', 'gate', 'integration', 'post-merge', 'one-shot'] as const;
type WorkType = typeof WORK_TYPES[number];
type CellState = 'runs' | 'available' | 'waiting' | 'blocked' | 'special';
interface WorkCell {
  work: WorkType;
  state: CellState;
  reason: PlacementCopyKey;
  busy: number | null;
  free: number | null;
  loadPerCore: number | null;
  limit: number | null;
  slots: number | null;
  subject: string | null;
  runnerId: string | null;
}
interface WorkHost {
  id: string;
  name: string;
  taskServer: boolean;
  publicWeb: boolean;
  load: number | null;
  cores: number | null;
  cpu: number | null;
  pressure: 'full' | 'idle' | 'normal' | 'unknown';
  cells: WorkCell[];
}
interface WorkPlacementData {
  hosts: WorkHost[];
  projects: { id: string; name: string; location: string }[];
  project: string | null;
  host?: string | null;
  blocks: { id: PlacementCopyKey; state: 'in-use' | 'off' | 'missing' | 'unknown'; source: string; mode: string | null;
    delivered?: boolean | null; explanation?: PlacementCopyKey | null; observation?: PlacementCopyKey | null }[];
  enrollOnHost: string | null;
  sshHost: string | null;
  unevenLoad: boolean;
}

@Component({
  selector: 'app-work-placement',
  imports: [StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './work-placement.component.html',
  styleUrl: './work-placement.component.scss',
})
export class WorkPlacementComponent {
  private readonly http = inject(HttpClient);
  private readonly destroy = inject(DestroyRef);
  private readonly remedy = inject(RemedyNavigationService);
  private readonly element = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly language = placementLanguage();
  readonly t = PLACEMENT_COPY[this.language];
  readonly workTypes = WORK_TYPES;
  readonly data = signal<WorkPlacementData | null>(null);
  readonly project = signal('');
  readonly host = signal('');
  readonly selectionPending = computed(() => this.project() !== (this.data()?.project ?? '') ||
    this.host() !== (this.data()?.host ?? ''));
  readonly pinned = computed(() => this.data()?.projects.find(item =>
    item.id === this.project() && item.location !== 'local' && !item.location.startsWith('class:')));
  readonly failed = signal(false);
  readonly busy = signal(false);
  readonly cellTone = { runs: 'success', available: 'info', waiting: 'warning', blocked: 'neutral', special: 'info' } as const;
  readonly blockTone = { 'in-use': 'success', off: 'neutral', missing: 'neutral', unknown: 'neutral' } as const;
  private readSequence = 0;
  private readonly numberFormat = new Intl.NumberFormat(this.language, { maximumFractionDigits: 2 });
  private readonly percentFormat = new Intl.NumberFormat(this.language, { style: 'percent', maximumFractionDigits: 1 });

  constructor() {
    this.read();
    afterNextRender(() => this.element.nativeElement.querySelector('h2')?.focus());
    const refresh = window.setInterval(() => this.refreshUnlessBusy(), 10_000);
    this.destroy.onDestroy(() => window.clearInterval(refresh));
  }

  read(project = this.project(), host = this.host()): void {
    const sequence = ++this.readSequence;
    this.project.set(project);
    this.host.set(host);
    const params: Record<string, string> = {};
    if (project) params['project'] = project;
    if (host) params['host'] = host;
    this.busy.set(true);
    this.http.get<WorkPlacementData>('/api/v1/operations/structure/work-placement', { params })
      .pipe(takeUntilDestroyed(this.destroy))
      .subscribe({
        next: data => {
          if (sequence !== this.readSequence) return;
          this.data.set(data);
          this.project.set(data.project ?? '');
          this.host.set(data.host ?? '');
          this.failed.set(false);
          this.busy.set(false);
        },
        error: () => {
          if (sequence !== this.readSequence) return;
          this.failed.set(true);
          this.busy.set(false);
        },
      });
  }

  refreshUnlessBusy(): void {
    if (!this.busy()) this.read();
  }

  number(value: number): string { return this.numberFormat.format(value); }
  percent(value: number): string { return this.percentFormat.format(value / 100); }

  cell(host: WorkHost, work: WorkType): WorkCell | undefined {
    return host.cells.find(item => item.work === work);
  }

  reason(cell: WorkCell): string {
    if (cell.reason === 'claim-load' && cell.loadPerCore != null && cell.limit != null) {
      return `${this.t['claim-load']} ${this.number(cell.loadPerCore)} · ${this.t.limit} ${this.number(cell.limit)}`;
    }
    if ((cell.reason === 'project-pinned' || cell.reason === 'project-class' || cell.reason === 'project-policy') && cell.subject) {
      return `${this.t[cell.reason]} ${cell.subject}.`;
    }
    return this.t[cell.reason];
  }

  hostLink(runnerId?: string): string {
    return withRouteSegment(location.hash, runnerId ? executionHostRoute(runnerId) : '/workspace/settings/environment');
  }

  openProjectSettings(project: string): void {
    this.remedy.openProjectSetting(project, 'execution-runner');
  }
}
