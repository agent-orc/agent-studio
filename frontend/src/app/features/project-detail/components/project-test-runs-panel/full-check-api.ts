import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { EMPTY, expand, reduce } from 'rxjs';
import type { Detail, Finding, Page, Summary } from './full-checks';

@Injectable()
export class FullCheckApi {
  private readonly http = inject(HttpClient);

  root(project: string): string {
    return '/api/projects/' + encodeURIComponent(project);
  }

  checks(project: string) {
    const read = (page: number) => this.http.get<Page<Summary>>(this.root(project) + '/test-runs/checks', {
      params: { page, pageSize: 200 },
    });
    return read(1).pipe(
      expand(page => page.page * page.pageSize < page.total ? read(page.page + 1) : EMPTY),
      reduce((rows, page) => rows.concat(page.items), [] as Summary[]),
    );
  }

  detail(project: string, run: string) {
    const url = this.root(project) + '/test-runs/checks/' + encodeURIComponent(run);
    const read = (page: number, suitePage: number, stagePage: number) =>
      this.http.get<Detail>(url, { params: { pageSize: 200, page, suitePage, stagePage } });
    return read(1, 1, 1).pipe(
      expand(part => {
        const { redTests, suites, stageCount, stagePage } = part;
        const moreRed = redTests.page * redTests.pageSize < redTests.total;
        const moreSuites = suites.page * suites.pageSize < suites.total;
        const moreStages = stagePage * 200 < stageCount;
        return moreRed || moreSuites || moreStages
          ? read(redTests.page + Number(moreRed), suites.page + Number(moreSuites), stagePage + Number(moreStages))
          : EMPTY;
      }),
      reduce((all: Detail, part) => ({
        ...part,
        check: { ...part.check, stages: all.stagePage === part.stagePage ? all.check.stages : all.check.stages.concat(part.check.stages) },
        suites: mergePage(all.suites, part.suites),
        redTests: mergePage(all.redTests, part.redTests),
      })),
    );
  }

  update(project: string, finding: Finding, action: string, cause: string) {
    const base = this.root(project);
    if (action === 'mute') {
      return this.http.post(base + '/test-quarantines/start', {
        test: finding.test, suiteId: finding.suite, runId: finding.runId, card: finding.card,
        kind: 'report-only', incidentFingerprint: 'full-check-' + finding.testId + '-' + finding.runId.slice(-32),
        reason: finding.cause?.slice(0, 280) || 'Investigating a red full check',
      });
    }
    return this.http.post(base + '/test-runs/findings/' + finding.testId, { action, cause });
  }
}

function mergePage<T>(all: Page<T>, next: Page<T>): Page<T> {
  return all.page === next.page ? all : { ...next, items: all.items.concat(next.items) };
}
