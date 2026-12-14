import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { formatUtc, hostSlots } from '../../models/run-figures';
import { readValue, runRead } from '../../models/run-read';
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
  templateUrl: './run-hosts.html',
  styleUrl: './run-hosts.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunHostsComponent {
  readonly usage = input<RunUsageSnapshot | null>(null);
  readonly usageFailed = input(false);

  protected readonly execution = runRead(inject(HttpClient).get<RunExecutionSnapshot>('/api/v1/operations/structure/execution'));
  protected readonly hosts = computed(() => hostSlots(readValue(this.execution())));
  protected readonly sampledAt = computed(() => readValue(this.execution())?.sampledAt ?? null);
  protected readonly pools = computed(() => this.usage()?.slots ?? null);
  protected readonly utc = formatUtc;

  protected poolLabel(name: string): string {
    return POOL_LABEL[name] ?? name;
  }
}
