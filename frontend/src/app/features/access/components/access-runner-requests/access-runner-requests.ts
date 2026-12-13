import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterRenderEffect, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { firstValueFrom, timer } from 'rxjs';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { PageSectionComponent } from '../../../../components/page-section/page-section.component';
import { routeSegmentOf } from '../../../../core/navigation/url-hash.util';
import { formatAccessTime } from '../../models/access.model';
import { enrollmentMemory, HOST_PURPOSE_LABELS, type RunnerEnrollmentRequest } from '../../models/runner-enrollment-request.model';
import { AccessService } from '../../services/access.service';

const REQUESTS = '/api/auth/runner-enrollment-requests';

@Component({
  selector: 'app-access-runner-requests',
  imports: [OwnerStepUpComponent, PageSectionComponent],
  templateUrl: './access-runner-requests.html',
  styleUrl: './access-runner-requests.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(window:hashchange)': 'followLink()' },
})
export class AccessRunnerRequestsComponent {
  private readonly http = inject(HttpClient);
  private readonly access = inject(AccessService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly destroyRef = inject(DestroyRef);
  private loading = false;
  private decisionVersion = 0;
  private lastFocused: string | null = null;
  private readonly linked = signal<string | null>(null);
  readonly requests = signal<readonly RunnerEnrollmentRequest[]>([]);
  readonly loadError = signal(false);
  readonly loaded = signal(false);
  readonly pending = signal(false);
  readonly verifying = signal(false);
  readonly decisions = signal<{ id: string; message: string } | null>(null);
  readonly result = signal('');
  readonly approving = signal<string | null>(null);
  readonly omitted = signal<ReadonlyMap<string, ReadonlySet<string>>>(new Map());
  readonly purposeLabels = HOST_PURPOSE_LABELS;
  readonly memory = enrollmentMemory;
  readonly time = formatAccessTime;
  readonly projectNames = computed(() => new Map(this.access.projects().map(project => [project.id.toLowerCase(), project.displayName])));

  constructor() {
    this.followLink();
    timer(0, 10_000).pipe(takeUntilDestroyed()).subscribe(() => void this.load());
    afterRenderEffect(() => {
      const id = this.linked();
      if (!id || this.lastFocused === id || !this.requests().some(request => request.id === id)) return;
      this.lastFocused = id;
      Array.from(this.host.nativeElement.querySelectorAll<HTMLElement>('[data-enrollment-id]'))
        .find(row => row.dataset['enrollmentId'] === id)?.focus();
    });
  }

  followLink(): void {
    const query = routeSegmentOf(window.location.hash)?.split('?')[1];
    const next = new URLSearchParams(query).get('enrollmentRequest');
    if (next === this.linked()) return;
    this.lastFocused = null;
    this.linked.set(next);
    if (next) void this.load();
  }

  async load(): Promise<void> {
    if (this.loading || this.pending()) return;
    this.loading = true;
    const version = this.decisionVersion;
    try {
      const requests = await firstValueFrom(this.http.get<RunnerEnrollmentRequest[]>(REQUESTS)
        .pipe(takeUntilDestroyed(this.destroyRef)));
      if (version !== this.decisionVersion) return;
      this.requests.set(requests);
      this.loaded.set(true);
      this.loadError.set(false);
      if (!requests.some(request => request.id === this.approving())) this.approving.set(null);
      this.omitted.update(current => new Map(requests.flatMap(request => {
        const excluded = current.get(request.id);
        return excluded ? [[request.id, excluded] as const] : [];
      })));
    } catch {
      if (this.destroyRef.destroyed || version !== this.decisionVersion) return;
      this.loadError.set(true);
      this.requests.set([]);
      this.approving.set(null);
    } finally {
      this.loading = false;
    }
  }

  setProject(request: RunnerEnrollmentRequest, project: string, include: boolean): void {
    this.omitted.update(current => {
      const excluded = new Set(current.get(request.id));
      if (include) excluded.delete(project);
      else excluded.add(project);
      return new Map(current).set(request.id, excluded);
    });
  }

  async decide(request: RunnerEnrollmentRequest, approve: boolean): Promise<void> {
    if (this.pending()) return;
    this.pending.set(true);
    this.decisionVersion++;
    this.decisions.set(null);
    this.result.set('');
    const projects = request.projects.filter(project => this.projectNames().has(project.toLowerCase())
      && !this.omitted().get(request.id)?.has(project));
    try {
      await firstValueFrom(this.http.post(`${REQUESTS}/${encodeURIComponent(request.id)}/${approve ? 'approve' : 'reject'}`,
        approve ? { projects } : {}).pipe(takeUntilDestroyed(this.destroyRef)));
      this.requests.update(requests => requests.filter(current => current.id !== request.id));
      this.approving.set(null);
      this.result.set(approve ? `Approved ${request.name}. The host can now finish enrollment.` : `Rejected ${request.name}.`);
    } catch (failure) {
      if (this.destroyRef.destroyed) return;
      const message = failure instanceof HttpErrorResponse && typeof failure.error?.message === 'string'
        ? failure.error.message : 'The enrollment decision could not be saved.';
      this.decisions.set({ id: request.id, message });
    } finally {
      this.pending.set(false);
    }
  }
}
