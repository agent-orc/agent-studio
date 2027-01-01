import { HttpClient } from '@angular/common/http';
import { inject } from '@angular/core';
import { map } from 'rxjs';
import type { CodingHostCapacity } from '../../../models/coding-host-capacity';
import { roleSlotTotal } from '../models/role-slots';
import type { RemoteHost, TaskServerRunnerCapabilitySnapshot } from '../models/remote-host.model';

export function readRunnerCapabilities(http: HttpClient) {
  return http.get<TaskServerRunnerCapabilitySnapshot[]>('/api/v1/management/remote-hosts');
}

export function serviceRole(snapshot: TaskServerRunnerCapabilitySnapshot): RemoteHost['serviceRole'] {
  if (snapshot.capabilities.some(capability => capability.key === 'integration-executor')) return 'integration';
  if (snapshot.capabilities.some(capability => capability.key === 'executor:review')) return 'review';
  if (snapshot.capabilities.some(capability => capability.key === 'executor:coding')) return 'coding';
  return /review/i.test(`${snapshot.runnerId} ${snapshot.name}`) ? 'review' : 'runner';
}

export function codingCapacityReader() {
  const http = inject(HttpClient);
  return () => readRunnerCapabilities(http).pipe(map(runners => {
    const hosts = new Map<string, CodingHostCapacity>();
    // Several processes may report the same physical host. Count it once and
    // prefer the most recent coding runner, as the quota endpoint does.
    for (const runner of [...runners].sort((a, b) => Date.parse(a.lastSeenAt) - Date.parse(b.lastSeenAt))) {
      const role = serviceRole(runner);
      if (role !== 'coding' && role !== 'runner') continue;
      const name = runner.hostId.toLowerCase();
      const previous = hosts.get(name);
      const needsUpdate = runner.capabilities.some(item => item.key.startsWith('codex-sign-in:') &&
        item.credentialHealth !== 'invalid' && item.signal !== 'signed-out' && item.placeLimit == null);
      hosts.set(name, {
        slots: roleSlotTotal(runner) ?? previous?.slots ?? null,
        needsUpdate,
      });
    }
    return hosts;
  }));
}
