import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { EMPTY, Observable, expand, forkJoin, map, switchMap, takeLast, timer } from 'rxjs';
import type {
  ProductStateAvailability,
  ProductStateQuery,
  ProductStateResponse,
} from '../models/product-state.model';

/** Waits for the first background read of a project; it finishes within seconds. */
export const PRODUCT_STATE_WARMING_RETRIES = 6;
export const PRODUCT_STATE_WARMING_DELAY_MS = 1500;
/** Subjects per request stay well below the server's request-line limit and its 500-subject cap. */
export const PRODUCT_STATE_MAX_QUERY_CHARS = 3000;
export const PRODUCT_STATE_MAX_SUBJECTS = 200;

const AVAILABILITY_ORDER: readonly ProductStateAvailability[] = ['warming', 'unavailable', 'partial', 'complete'];

/**
 * The one client of `GET /api/product-state` (AGT-4785). Lists ask for all
 * their objects at once; a long list is split into a few requests whose
 * answers merge in request order. While the backend still warms the project's
 * delivery facts, the read retries a few times and then answers the last
 * (warming) response, so a caller never waits without end.
 */
@Injectable({ providedIn: 'root' })
export class ProductStateService {
  private readonly http = inject(HttpClient);

  read(project: string, query: ProductStateQuery): Observable<ProductStateResponse> {
    const parts = split(query);
    if (parts.length === 1) return this.readOne(project, parts[0]);
    return forkJoin(parts.map(part => this.readOne(project, part))).pipe(map(merge));
  }

  private readOne(project: string, query: ProductStateQuery): Observable<ProductStateResponse> {
    const params: Record<string, string> = { project };
    if (query.cards?.length) params['cards'] = query.cards.join(',');
    if (query.documents?.length) params['documents'] = query.documents.join(',');
    if (query.paths?.length) params['paths'] = query.paths.join(',');
    if (query.releases) params['releases'] = 'true';
    const fetch = () => this.http.get<ProductStateResponse>('/api/product-state', { params });
    return fetch().pipe(
      expand((response, attempt) => response.availability === 'warming' && attempt < PRODUCT_STATE_WARMING_RETRIES
        ? timer(PRODUCT_STATE_WARMING_DELAY_MS).pipe(switchMap(fetch))
        : EMPTY),
      takeLast(1),
    );
  }
}

function split(query: ProductStateQuery): ProductStateQuery[] {
  const parts: { cards: string[]; documents: string[]; paths: string[] }[] = [];
  let current = { cards: [] as string[], documents: [] as string[], paths: [] as string[] };
  let chars = 0;
  let subjects = 0;
  for (const kind of ['cards', 'documents', 'paths'] as const) {
    for (const subject of query[kind] ?? []) {
      const size = encodeURIComponent(subject).length + 3;
      if (subjects > 0 && (chars + size > PRODUCT_STATE_MAX_QUERY_CHARS || subjects >= PRODUCT_STATE_MAX_SUBJECTS)) {
        parts.push(current);
        current = { cards: [], documents: [], paths: [] };
        chars = 0;
        subjects = 0;
      }
      current[kind].push(subject);
      chars += size;
      subjects++;
    }
  }
  parts.push(current);
  return parts.map((part, index) => ({ ...part, releases: index === 0 && query.releases }));
}

function merge(responses: ProductStateResponse[]): ProductStateResponse {
  const availability = AVAILABILITY_ORDER.find(state => responses.some(response => response.availability === state))
    ?? responses[0].availability;
  return {
    ...responses[0],
    availability,
    detail: responses.find(response => response.detail)?.detail ?? null,
    cards: responses.flatMap(response => response.cards),
    documents: responses.flatMap(response => response.documents),
    paths: responses.flatMap(response => response.paths),
  };
}
