import { READ_CODING_CAPACITY } from '../../../models/coding-host-capacity';
import { Injectable, inject } from '@angular/core';
import { catchError, map, of, switchMap } from 'rxjs';
import type { CodexSettings } from '../models/codex-runs';
import { QuotaApiService } from './quota-api.service';

@Injectable()
export class CodexCapacity {
  private readonly quota = inject(QuotaApiService);
  private readonly readSlots = inject(READ_CODING_CAPACITY);

  read() {
    return this.quota.getCodexRuns().pipe(switchMap(settings => this.withSlots(settings)));
  }

  // Older Studio responses leave capacity on the Task Server. An unavailable
  // registry must never turn a successful settings write into a failed save.
  withSlots(settings: CodexSettings) {
    if (!settings.hosts.some(host => host.hostSlotsInForce == null && host.state !== 'offline')) {
      return of(settings);
    }
    return this.readSlots().pipe(
      map(registry => ({
        ...settings,
        hosts: settings.hosts.map(host => {
          const runner = registry.get(host.hostname.toLowerCase());
          if (!runner || host.state === 'offline') return host;
          return {
            ...host,
            needsUpdate: runner.needsUpdate,
            hostSlotsInForce: host.hostSlotsInForce ?? runner.slots,
          };
        }),
      })),
      catchError(() => of(settings)),
    );
  }
}
