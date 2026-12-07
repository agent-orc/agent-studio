import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ApiMemorySnapshot } from '../models/api-memory.model';

/** Read client for the API memory monitor (`ApiMemoryEndpoints.cs`). */
@Injectable({ providedIn: 'root' })
export class ApiMemoryService {
  private readonly http = inject(HttpClient);

  getSnapshot(): Observable<ApiMemorySnapshot> {
    return this.http.get<ApiMemorySnapshot>('/api/diagnostics/api-memory');
  }
}
