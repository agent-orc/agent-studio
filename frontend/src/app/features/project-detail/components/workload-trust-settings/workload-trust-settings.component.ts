import { FetchBackend, HttpClient } from '@angular/common/http';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent } from '@studio/ui';
import { AuthSessionState } from '../../../../services/auth.service';

const targetLabels: Record<string, string> = {
  aws: 'AWS', 'google-cloud': 'Google Cloud', azure: 'Azure', kubernetes: 'Kubernetes',
  anthropic: 'Anthropic', openai: 'OpenAI',
};

interface SetupBlock {
  label: string;
  text: string;
}

interface TrustTarget {
  id: string;
  kind: string;
  environment: string;
  issuer: string;
  subject: string;
  audience: string;
  credentialMode?: 'federated' | 'stored-secret' | null;
  credentialLifetime?: 'short-lived' | 'long-lived' | null;
  probeConfigured: boolean;
  setup: SetupBlock[];
}

interface ProbeResult {
  accepted: boolean;
  reason: string;
  targetStatus?: number;
}

@Component({
  selector: 'app-workload-trust-settings',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, StatusIndicatorComponent],
  providers: [FetchBackend],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workload-trust-settings.component.html',
  styleUrl: './workload-trust-settings.component.scss',
})
export class WorkloadTrustSettingsComponent {
  readonly projectName = input.required<string>();
  private readonly auth = inject(AuthSessionState);
  private readonly http = inject(HttpClient);
  // Runner authentication is independent of the human session, including failures.
  private readonly runnerHttp = new HttpClient(inject(FetchBackend));
  private readonly destroyRef = inject(DestroyRef);
  readonly targets = signal<TrustTarget[]>([]);
  readonly selectedIndex = signal(0);
  readonly selected = computed(() => this.targets()[this.selectedIndex()]);
  readonly loadFailed = signal(false);
  readonly copyStatus = signal('');
  readonly probe = signal<ProbeResult | null>(null);
  readonly probing = signal(false);

  constructor() {
    effect(onCleanup => {
      const project = this.projectName();
      const session = this.auth.status();
      if (session?.profile !== 'local' && !session?.authenticated) return;
      this.targets.set([]);
      this.select(0);
      this.probing.set(false);
      this.loadFailed.set(false);
      const request = this.http.get<TrustTarget[]>(`/api/projects/${encodeURIComponent(project)}/workload-identity/targets`)
        .subscribe({
          next: rows => this.targets.set(rows),
          error: error => this.loadFailed.set(error.status !== 403 && error.status !== 404),
        });
      onCleanup(() => request.unsubscribe());
    });
  }

  label(target: TrustTarget): string {
    return targetLabels[target.kind] ?? target.kind;
  }

  select(index: number): void {
    this.selectedIndex.set(index);
    this.probe.set(null);
    this.copyStatus.set('');
  }

  async copy(block: SetupBlock): Promise<void> {
    try {
      await navigator.clipboard.writeText(block.text);
      this.copyStatus.set(`Copied ${block.label}.`);
    } catch {
      this.copyStatus.set('Clipboard unavailable. Select the setup text to copy it.');
    }
  }

  exchange(event: Event, target: TrustTarget, job: HTMLInputElement, lease: HTMLInputElement,
           runner: HTMLInputElement): void {
    event.preventDefault();
    if (this.probing() || !job.value.trim() || !lease.value.trim() || !runner.value.trim()) return;
    this.copyStatus.set('');
    this.probe.set(null);
    this.probing.set(true);
    const headers = { Authorization: `Bearer ${runner.value.trim()}` };
    const workload = {
      kind: 'deploy-job', project: this.projectName(), jobId: job.value.trim(), leaseToken: lease.value.trim(),
    };
    runner.value = '';
    lease.value = '';
    this.runnerHttp.post<ProbeResult>('/api/runner/workload-identity/probe', {
      target: target.id, audience: target.audience, workload,
    }, { headers, credentials: 'omit', redirect: 'error' }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        if (this.selected() !== target) return;
        this.probe.set(result);
        this.probing.set(false);
      },
      error: error => {
        const code = error.error?.error;
        const reason: Record<string, string> = {
          'runner-authentication-required': 'Runner credential was refused.',
          'production-approval-required': 'Production approval is required.',
          'workload-lease-invalid': 'The deploy lease is missing or expired.',
          'workload-identity-denied': 'The runner does not own this deploy lease.',
          'target-workload-mismatch': 'The deploy lease belongs to another target environment.',
          'probe-target-unconfigured': 'The target probe is not configured.',
          'audience-denied': 'This audience is not allowed for the target.',
        };
        if (this.selected() !== target) return;
        this.probe.set({ accepted: false, reason: reason[code] ?? 'Studio could not perform the exchange.' });
        this.probing.set(false);
      },
    });
  }
}
