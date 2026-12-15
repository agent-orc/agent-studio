import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { map } from 'rxjs';
import type { DecisionChangeEntry } from '../decision-desk/change-decision-list/change-decision-list';
import { DecisionHistory } from '../decision-desk/decision-history/decision-journal';

@Injectable()
export class DecisionListReads {
  readonly allowed = signal(false);
  private readonly version = signal(0);
  private readonly http = inject(HttpClient);
  private readonly journal = inject(DecisionHistory);

  readonly log = rxResource({
    params: () => this.allowed() ? this.version() : undefined,
    stream: () => this.journal.read().pipe(map(entries => entries.sort((a, b) =>
      Date.parse(b.timeUtc) - Date.parse(a.timeUtc) || b.cursor - a.cursor))),
  });
  readonly changes = rxResource({
    params: () => this.allowed() ? this.version() : undefined,
    stream: () => this.http.get<DecisionChangeEntry[]>('/api/decision-records/changes')
      .pipe(map(entries => Array.isArray(entries) ? entries : [])),
  });

  refresh(): void {
    this.version.update(value => value + 1);
  }
}
