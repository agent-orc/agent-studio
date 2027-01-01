import type { Page, Route } from '@playwright/test';

function json(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

export const date = (i: number, seconds = 0) => new Date(Date.UTC(2026, 11, 28, 17 - i, 0, seconds)).toISOString();
export const failures = [
  { testId: 31, suite: 'Studio.Tests', className: 'Delivery.Gate', name: 'Keeps the previous release', durationMs: 132, message: 'Expected the active release to remain 2.4.1. Received 2.4.2.' },
  { testId: 47, suite: 'frontend', className: 'board.spec.ts', name: 'Restores the selected lane', durationMs: 220, message: 'Expected Ready, received Backlog.' },
];
export const checks = Array.from({ length: 60 }, (_, i) => ({
  check: { runId: 'run-' + i, trigger: 'post-merge', commit: (i === 3 ? 0 : i).toString(16).padStart(3, 'a') + '9d4c017d48', finished: i !== 8,
    startedAtUtc: date(i), finishedAtUtc: date(i, i === 8 ? 94 : 420 + (i * 41 % 170)), stages: [] },
  suiteCount: 3, total: i === 8 ? 302 : 14802, redCount: i === 0 ? 2 : i === 6 || i === 21 ? 1 : 0, missingSuites: 0,
}));
const suites = [
  { suite: 'Studio.Tests', total: 11562, passed: 11560, failed: 1, skipped: 1, status: 'reported' },
  { suite: 'frontend', total: 2938, passed: 2937, failed: 1, skipped: 0, status: 'reported' },
  { suite: 'TaskServer.Tests', total: 302, passed: 302, failed: 0, skipped: 0, status: 'reported' },
];
function slice<T>(items: T[]) { return { items, total: items.length, page: 1, pageSize: 200 }; }

export async function seedBuilds(page: Page, allowed = true, count = 60) {
  const items = failures.map((test, i) => ({ ...test, test: test.className + '.' + test.name, runId: 'run-0', redCount: i ? 3 : 1,
    lastRed: date(0, 420), open: true, card: i ? 'FIX-72' : '', takenBy: i ? 'Ella' : '', cause: i ? 'The browser restores the filter after the first render.' : '',
    judgment: i ? 'Flaky' : 'Not decided', recent: Array.from({ length: 16 }, (_, j) => j === 15 || (i && j === 9) ? 'failed' : j === 7 ? 'no observation' : 'passed'),
    mutedUntil: '',
  }));
  await page.route(/\/api\/projects\/[^/]+\/test-runs\/.*/, route => {
    const url = new URL(route.request().url());
    const key = url.pathname.split('/test-runs/')[1];
    if (key === 'checks') return json(route, slice(checks.slice(0, count)));
    if (key === 'findings') return json(route, { items, suites: suites.map(s => s.suite), canWrite: allowed, canMute: allowed });
    if (key.startsWith('findings/')) {
      const row = items.find(item => String(item.testId) === key.split('/')[1])!;
      const body = route.request().postDataJSON();
      if (body.action === 'take') row.takenBy = 'Alex';
      if (body.action === 'cause') row.cause = body.cause;
      if (body.action === 'card') row.card = 'FIX-82';
      return json(route, row);
    }
    if (key.endsWith('/cards')) return json(route, [{key:'FIX-81',title:'Keep release data on rollback'}]);
    if (key.startsWith('checks/')) {
      const summary = checks.find(row => row.check.runId === key.split('/')[1])!;
      const stages = [{name:'Build',durationMs:43000},{name:'Studio.Tests',durationMs:210000},
        {name:'frontend',durationMs:146000},{name:'TaskServer.Tests',durationMs:21000}];
      return json(route, { check:{...summary.check, stages}, suites:slice(suites), redTests:slice(failures.slice(0,summary.redCount)),
        stageCount: stages.length, stagePage: 1 });
    }
    if (key.endsWith('/history')) return json(route, slice(checks.slice(0,10).map(row => ({
      runId:row.check.runId,finishedAtUtc:row.check.finishedAtUtc,durationMs:120,outcome:row.redCount ? 'failed' : 'passed',
      message:row.redCount ? failures[0].message : null,
    }))));
    const stats = [...failures, ...['Honours the retry limit', 'Keeps the evidence link', 'Restores a saved route', 'Uses the active project'].map(
      (name,i) => ({ name, testId: i + 80, suite: i % 2 ? 'TaskServer.Tests' : 'Studio.Tests', className: i % 2 ? 'Cards.History' : 'Delivery.Gate' }))]
      .map((test,i) => ({ ...test, totalMs: (6-i)*3015, typicalMs: (6-i)*55, redCount: items[i]?.redCount ?? 0 }))
      .filter(test => (!url.searchParams.get('suite') || test.suite === url.searchParams.get('suite'))
        && test.name.toLowerCase().includes(url.searchParams.get('search')?.toLowerCase() || ''));
    if (url.searchParams.get('sort') === 'red') stats.sort((a, b) => b.redCount - a.redCount);
    return json(route, slice(stats));
  });
  await page.route('**/test-quarantines/start', route => {
    const request = route.request().postDataJSON();
    if (request.kind !== 'report-only' || request.card !== 'FIX-82' || request.test !== items[0].test)
      return route.fulfill({ status: 400 });
    items[0].mutedUntil = '2027-01-04T17:07:00Z';
    return json(route, { expiresAtUtc: items[0].mutedUntil });
  });
}
