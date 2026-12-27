import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { firstLoad, type FirstLoadRead } from '../../../../utils/first-load';
import { formatUtc, hostSlots } from '../../models/run-figures';
import type { RunExecutionSnapshot, RunUsageSnapshot } from '../../models/run-sources';

const POOL_LABEL: Record<string, string> = { remote: 'Coding', review: 'Review', auto: 'Automatic' };

/**
 * Increment 3 Development page, Hosts & slots tab (AGT-5023): the slot pools
 * of the usage snapshot (`GET /api/usage/cockpit`, read by the shell) and, per
 * host, the executors with their advertised and occupied slots, the cards they
 * hold and the host CPU from `GET /api/v1/operations/structure/execution`.
 */
@Component({
  selector: 'app-run-hosts',
  imports: [FirstLoadComponent],
  templateUrl: './run-hosts.html',
  styleUrl: './run-hosts.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunHostsComponent {
  readonly usage = input<RunUsageSnapshot | null>(null);
  readonly usageRead = input.required<FirstLoadRead>();

  protected readonly execution = firstLoad(inject(HttpClient).get<RunExecutionSnapshot>('/api/v1/operations/structure/execution'));
  protected readonly hosts = computed(() => hostSlots(this.execution.value()));
  protected readonly sampledAt = computed(() => this.execution.value()?.sampledAt ?? null);
  protected readonly pools = computed(() => this.usage()?.slots ?? []);
  protected readonly utc = formatUtc;

  protected poolLabel(name: string): string {
    return POOL_LABEL[name] ?? name;
  }
}
