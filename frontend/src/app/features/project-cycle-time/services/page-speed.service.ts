import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import type { Observable } from 'rxjs';
import type { PageSpeedResponse } from '../models/page-speed.model';

/** Read client for the speed of the main pages after each deploy (`PageSpeedEndpoints.cs`). */
@Injectable({ providedIn: 'root' })
export class PageSpeedService {
  private readonly http = inject(HttpClient);

  load(): Observable<PageSpeedResponse> {
    return this.http.get<PageSpeedResponse>('/api/diagnostics/page-speed');
  }
}
