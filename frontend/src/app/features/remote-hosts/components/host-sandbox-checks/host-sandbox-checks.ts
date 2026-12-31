import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { capabilityReady } from '../../models/host-readiness';
import type { RemoteHost } from '../../models/remote-host.model';

const resultsWrite = 'coding:codex-results-write';
const checkoutRead = 'review:codex-checkout-read';

export function hostSandboxChecks(roles: readonly RemoteHost[]) {
  return roles.flatMap(role => (role.capabilityHealth ?? []).flatMap(check => {
    if (check.key !== resultsWrite && check.key !== checkoutRead) return [];
    const write = check.key === resultsWrite;
    const ready = capabilityReady(check);
    const label = write ? 'Codex research' : 'Codex review';
    const action = write ? 'write results' : 'read checkout';
    const status = !check.isFresh ? 'Check expired' : `${ready ? 'Can' : 'Cannot'} ${action}`;
    return [{
      key: `${role.id}:${check.key}`,
      capability: check.key,
      label: `${label}: ${status}`,
      ready,
      detail: check.isFresh && !ready ? check.detail || check.reason : null,
      showWriteHelp: write && check.isFresh && !ready,
    }];
  }));
}

@Component({
  selector: 'app-host-sandbox-checks',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './host-sandbox-checks.html',
  styleUrl: './host-sandbox-checks.scss',
})
export class HostSandboxChecksComponent {
  readonly checks = input.required<ReturnType<typeof hostSandboxChecks>>();
  readonly capabilities = input.required<readonly string[]>();
  readonly otherCapabilities = computed(() => this.capabilities().filter(name =>
    !this.checks().some(check => check.capability === name.split(' ', 1)[0])));
}
