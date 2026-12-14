import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type { ApiLatencySnapshot } from '../models/api-latency.model';

@Injectable({ providedIn: 'root' })
export class ApiLatencyService {
  private readonly http = inject(HttpClient);

  getSnapshot(): Observable<ApiLatencySnapshot> {
    return this.http.get<ApiLatencySnapshot>('/api/diagnostics/api-latency');
  }
}
