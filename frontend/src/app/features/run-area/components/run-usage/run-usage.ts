import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { formatUtc } from '../../models/run-figures';
import { readValue, runRead } from '../../models/run-read';
import type { RunCapacity, RunUsageSnapshot } from '../../models/run-sources';
import { WorkspaceScopeService } from '../../../../services/workspace-scope.service';

/**
 * Increment 3 Development page, Usage tab (AGT-5023): the subscription
 * windows and the runs of the usage snapshot (`GET /api/usage/cockpit`, read
 * by the shell) and the cards the capacity route holds or reroutes
 * (`GET /api/operator/capacity`).
 */
@Component({
  selector: 'app-run-usage',
  templateUrl: './run-usage.html',
  styleUrl: './run-usage.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunUsageComponent {
  readonly usage = input<RunUsageSnapshot | null>(null);
  readonly usageFailed = input(false);

  /** AGT-5115: runs and held cards of the header's workspace; subscription windows are shared. */
  private readonly scope = inject(WorkspaceScopeService);
  protected readonly capacity = runRead(inject(HttpClient).get<RunCapacity>('/api/operator/capacity'));
  protected readonly windows = computed(() => (this.usage()?.clis ?? []).flatMap(cli =>
    cli.windows.map(window => ({ key: `${cli.cliId}/${window.id}`, cli: cli.cliId, plan: cli.plan, window }))));
  protected readonly runs = computed(() => (this.usage()?.runs ?? []).filter(run => this.scope.includes(run.projectId)));
  protected readonly queued = computed(() => {
    const read = this.capacity();
    return read.state === 'ok' ? (readValue(read)?.queuedCards ?? []).filter(card => this.scope.includes(card.project)) : null;
  });
  protected readonly utc = formatUtc;

  protected cost(value: number | null): string {
    return value === null ? '—' : `$${value.toFixed(2)}`;
  }
}
