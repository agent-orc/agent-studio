import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import type { HostRecoveryView } from '../models/host-recovery.model';

@Injectable({ providedIn: 'root' })
export class HostRecoveryService {
  private readonly http = inject(HttpClient);

  /** Outages the Studio outage watch handed over and the latest service report of each Studio host. */
  read() {
    return this.http.get<HostRecoveryView>('/api/system/host-recovery');
  }
}
