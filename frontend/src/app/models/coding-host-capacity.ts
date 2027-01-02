import { InjectionToken } from '@angular/core';
import type { Observable } from 'rxjs';

export interface CodingHostCapacity {
  slots: number | null;
  needsUpdate: boolean;
}

export const READ_CODING_CAPACITY = new InjectionToken<() => Observable<ReadonlyMap<string, CodingHostCapacity>>>(
  'Read coding capacity per host',
);
