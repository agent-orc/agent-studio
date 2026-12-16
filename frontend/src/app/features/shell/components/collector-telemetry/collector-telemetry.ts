import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import type { ProjectEnvironmentDeclaration, ProjectEnvironments } from '../../../../models/project-overview.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';

interface NamespaceIdentity {
  cluster: string;
  namespace: string;
}

interface Mapping extends NamespaceIdentity {
  project: string;
  environment: string;
}

interface CollectorConfigurationResponse {
  activeClusters: string[];
  mappings: Mapping[];
  unmapped: (NamespaceIdentity & { count: number })[];
}

interface CollectorCredentialResponse {
  cluster: string;
  secret: string;
  metricsEndpoint: string;
}

const COLLECTORS = '/api/telemetry/collectors';
const CLUSTER_LABEL = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/;

@Component({
  selector: 'app-collector-telemetry',
  changeDetection: ChangeDetectionStrategy.OnPush,
  standalone: true,
  imports: [LoadingSurfaceComponent, PendingButtonDirective],
  templateUrl: './collector-telemetry.html',
  styleUrl: './collector-telemetry.scss',
})
export class CollectorTelemetryComponent {
  private readonly http = inject(HttpClient);
  private readonly confirmations = inject(ConfirmDialogService);
  protected readonly projects = inject(ProjectLookupService).allProjects;
  protected readonly configuration = signal<CollectorConfigurationResponse | null>(null);
  protected readonly credential = signal<CollectorCredentialResponse | null>(null);
  protected readonly pending = signal('');
  protected readonly error = signal('');
  protected readonly environmentError = signal('');
  protected readonly environments = signal<ProjectEnvironmentDeclaration[]>([]);
  protected readonly credentialCluster = signal('');
  protected readonly cluster = signal('');
  protected readonly namespace = signal('');
  protected readonly project = signal('');
  protected readonly environment = signal('');
  protected readonly canSave = computed(() => this.validLabel(this.cluster()) && this.validLabel(this.namespace())
    && this.environments().some(item => item.id === this.environment()));
  protected readonly validLabel = (label: string) => CLUSTER_LABEL.test(label);

  constructor() {
    void this.refresh();
    effect(onCleanup => {
      const project = this.project();
      this.environments.set([]);
      this.environmentError.set('');
      if (!project) return;
      const request = this.http.get<ProjectEnvironments>(`/api/projects/${encodeURIComponent(project)}/environments`)
        .subscribe({
          next: response => this.environments.set(response.environments.map(row => row.declaration)),
          error: () => this.environmentError.set('Environments could not be loaded.'),
        });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected refresh(): Promise<void> {
    return this.run('refresh', async () => {
      this.configuration.set(await firstValueFrom(this.http.get<CollectorConfigurationResponse>(COLLECTORS)));
    });
  }

  protected issue(cluster: string): Promise<void> {
    return this.run('issue', () => this.issueCredential(cluster));
  }

  protected async rotate(cluster: string): Promise<void> {
    if (!await this.confirmations.confirm({
      title: 'Rotate collector credential?',
      message: `Collectors for ${cluster} will need the replacement token to resume sending metrics.`,
      eyebrow: 'Cluster telemetry',
      confirmLabel: 'Rotate credential',
      kind: 'danger',
    })) return;
    await this.run('rotate:' + cluster, () => this.issueCredential(cluster));
  }

  protected async revoke(cluster: string): Promise<void> {
    if (!await this.confirmations.confirm({
      title: 'Revoke collector credential?',
      message: `Collectors for ${cluster} will stop authenticating with this token.`,
      eyebrow: 'Cluster telemetry',
      confirmLabel: 'Revoke credential',
      kind: 'danger',
    })) return;
    await this.run('revoke:' + cluster, async () => {
      await firstValueFrom(this.http.delete(this.credentialUrl(cluster)));
      this.configuration.update(state => state && {
        ...state, activeClusters: state.activeClusters.filter(item => item !== cluster),
      });
      if (this.credential()?.cluster === cluster) this.credential.set(null);
    });
  }

  protected edit(event: MouseEvent, row: NamespaceIdentity, field: HTMLInputElement): void {
    event.preventDefault();
    const mapping = this.configuration()?.mappings.find(item => sameNamespace(item, row));
    this.cluster.set(row.cluster);
    this.namespace.set(row.namespace);
    this.project.set(mapping?.project ?? '');
    this.environment.set(mapping?.environment ?? '');
    field.focus();
  }

  protected save(): Promise<void> {
    const row = { cluster: this.cluster(), namespace: this.namespace(), project: this.project(), environment: this.environment() };
    return this.run('save', async () => {
      const { project, environment } = row;
      await firstValueFrom(this.http.put(this.mappingUrl(row), { project, environment }));
      this.configuration.update(state => state && {
        ...state,
        mappings: state.mappings.some(item => sameNamespace(item, row))
          ? state.mappings.map(item => sameNamespace(item, row) ? row : item)
          : [...state.mappings, row],
      });
    });
  }

  protected async remove(row: Mapping): Promise<void> {
    if (!await this.confirmations.confirm({
      title: 'Remove namespace mapping?',
      message: `New points from ${row.namespace} in ${row.cluster} will be discarded until a mapping is added.`,
      eyebrow: 'Cluster telemetry',
      confirmLabel: 'Remove mapping',
      kind: 'danger',
    })) return;
    await this.run('remove:' + row.cluster + '/' + row.namespace, async () => {
      await firstValueFrom(this.http.delete(this.mappingUrl(row)));
      this.configuration.update(state => state && {
        ...state, mappings: state.mappings.filter(item => !sameNamespace(item, row)),
      });
    });
  }

  private async issueCredential(cluster: string): Promise<void> {
    const credential = await firstValueFrom(this.http.post<CollectorCredentialResponse>(this.credentialUrl(cluster), {}));
    this.credential.set(credential);
    this.configuration.update(state => state && {
      ...state, activeClusters: [...new Set([...state.activeClusters, credential.cluster])].sort(),
    });
    this.credentialCluster.set('');
  }

  private credentialUrl(cluster: string): string {
    return `${COLLECTORS}/${encodeURIComponent(cluster)}/credential`;
  }

  private mappingUrl(row: NamespaceIdentity): string {
    return `${COLLECTORS}/${encodeURIComponent(row.cluster)}/namespaces/${encodeURIComponent(row.namespace)}`;
  }

  private async run(action: string, operation: () => Promise<void>): Promise<void> {
    if (this.pending()) return;
    this.pending.set(action);
    this.error.set('');
    try {
      await operation();
    } catch (error) {
      const message: unknown = error instanceof HttpErrorResponse ? error.error?.message : null;
      this.error.set(typeof message === 'string' ? message : action === 'refresh'
        ? 'Collector settings could not be loaded.' : 'The collector settings change could not be confirmed.');
    } finally {
      this.pending.set('');
    }
  }
}

function sameNamespace(first: NamespaceIdentity, second: NamespaceIdentity): boolean {
  return first.cluster === second.cluster && first.namespace === second.namespace;
}
