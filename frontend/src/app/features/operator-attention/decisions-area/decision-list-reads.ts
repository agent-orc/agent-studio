import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { map } from 'rxjs';
import type { DecisionChangeEntry } from '../decision-desk/change-decision-list/change-decision-list';
import { DecisionHistory } from '../decision-desk/decision-history/decision-journal';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';

@Injectable()
export class DecisionListReads {
  readonly allowed = signal(false);
  private readonly version = signal(0);
  private readonly http = inject(HttpClient);
  private readonly journal = inject(DecisionHistory);
  private readonly scope = inject(WorkspaceScopeService);

  readonly log = rxResource({
    params: () => this.allowed() ? this.version() : undefined,
    stream: () => this.journal.read().pipe(map(entries => entries.sort((a, b) =>
      Date.parse(b.timeUtc) - Date.parse(a.timeUtc) || b.cursor - a.cursor))),
  });
  /** The decision log of the header's workspace (AGT-5115); null until the log arrived. */
  readonly logEntries = computed(() => this.log.hasValue()
    ? this.log.value().filter(entry => this.scope.includes(entry.project)) : null);
  /** Change records carry no project, so every workspace lists all of them. */
  readonly changes = rxResource({
    params: () => this.allowed() ? this.version() : undefined,
    stream: () => this.http.get<DecisionChangeEntry[]>('/api/decision-records/changes')
      .pipe(map(entries => Array.isArray(entries) ? entries : [])),
  });

  refresh(): void {
    this.version.update(value => value + 1);
  }
}
