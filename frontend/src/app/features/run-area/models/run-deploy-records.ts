import type { HttpClient } from '@angular/common/http';
import { EMPTY, expand, of, reduce } from 'rxjs';
import type { RunDeployRecordPage } from './run-sources';

const PAGE_SIZE = 25;
const DEPLOY_WINDOW_START = Date.parse('2026-12-09T00:00:00Z');

export function recentDeployRecords(http: HttpClient) {
  return deployPage(http, 0);
}

/** Keep reading until the oldest record is outside the prototype's reporting window. */
export function deployRecordsInWindow(http: HttpClient, first: RunDeployRecordPage) {
  return deployPageSequence(http, first).pipe(
    reduce((count, page) => count + page.items.filter(record => !record.project && Date.parse(record.startedAtUtc) >= DEPLOY_WINDOW_START).length, 0),
  );
}

function deployPageSequence(http: HttpClient, first: RunDeployRecordPage) {
  return of(first).pipe(expand(page => {
    const next = page.offset + page.items.length;
    const oldest = page.items.at(-1);
    return oldest && next < page.total && Date.parse(oldest.startedAtUtc) >= DEPLOY_WINDOW_START
      ? deployPage(http, next) : EMPTY;
  }));
}

function deployPage(http: HttpClient, offset: number) {
  return http.get<RunDeployRecordPage>('/api/operations/deploy-records', { params: { offset, limit: PAGE_SIZE } });
}
