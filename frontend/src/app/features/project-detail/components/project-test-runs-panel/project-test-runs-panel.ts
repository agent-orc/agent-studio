import { DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, HostListener, computed, effect, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DataGridComponent, GridCellDirective } from '../../../../components/data-grid';
import { routeSegmentOf } from '../../../../core/navigation/url-hash.util';
import { replaceStudioRouteQuery } from '../../../../core/navigation/studio-route';
import { FullCheckApi } from './full-check-api';
import { describe, duration, elapsed, findingColumns, suiteColumns, testColumns, verdict,
  type Card, type Finding, type Findings, type Observation, type Page, type Statistics,
  type Suite, type TestCase } from './full-checks';
import { FindingRowComponent } from './finding-row/finding-row';
import { CoverageTabComponent } from './coverage-tab/coverage-tab';
import { ImpactedTestsTabComponent } from './impacted-tests-tab/impacted-tests-tab';

function address() {
  const params = new URLSearchParams(routeSegmentOf(location.hash)?.split('?')[1]);
  const view = params.get('view');
  return {
    view: view === 'tests' || view === 'red' || view === 'impacted-tests' || view === 'coverage' ? view : 'overview',
    run: params.get('run'), test: Number(params.get('test')), name: params.get('name'),
    card: params.get('card'),
  };
}

@Component({
  selector: 'app-project-test-runs-panel',
  imports: [AppTooltipDirective, DatePipe, DecimalPipe, NgTemplateOutlet, DataGridComponent, GridCellDirective, EmptyStateComponent, LoadingSurfaceComponent,
    PaneTabsComponent, StatusIndicatorComponent, FindingRowComponent, ImpactedTestsTabComponent, CoverageTabComponent],
  providers: [FullCheckApi],
  templateUrl: './project-test-runs-panel.html',
  styleUrl: './project-test-runs-panel.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ProjectTestRunsPanelComponent {
  private readonly api = inject(FullCheckApi);
  readonly projectName = input.required<string>();
  readonly url = computed(() => this.api.root(this.projectName()) + '/test-runs');
  readonly route = signal(address());
  readonly tabs = [{ id: 'overview', label: 'Overview' }, { id: 'tests', label: 'Tests' }, { id: 'red', label: 'Red and flaky' },
    { id: 'impacted-tests', label: 'Impacted tests' }, { id: 'coverage', label: 'Coverage' }];
  readonly checks = rxResource({
    params: () => this.projectName(), stream: ({ params }) => this.api.checks(params),
  });
  readonly rows = computed(() => this.checks.hasValue() ? this.checks.value() : []);
  readonly checkPages = computed(() => {
    const rows = this.rows();
    return Array.from({ length: Math.ceil(rows.length / 60) }, (_, i) => rows.slice(i * 60, i * 60 + 60));
  });
  readonly selectedRow = computed(() => this.rows().find(row => row.check.runId === this.route().run));
  readonly latest = computed(() => this.rows()[0]);
  readonly latestCommit = computed(() => this.latest()?.check.commit);
  readonly selected = computed(() => this.route().run || this.latest()?.check.runId);
  readonly detail = rxResource({
    params: () => {
      const run = this.selected();
      return this.route().view === 'overview' && run ? { run, project: this.projectName() } : undefined;
    },
    stream: ({ params }) => this.api.detail(params.project, params.run),
  });
  readonly cards = httpResource<Card[]>(() => this.route().run
    ? this.url() + '/checks/' + encodeURIComponent(this.route().run!) + '/cards' : undefined);
  readonly findings = httpResource<Findings>(() => this.url() + '/findings');
  readonly red = computed(() => this.findings.hasValue() ? this.findings.value().items : []);
  readonly open = computed(() => this.red().filter(row => row.open));
  readonly missing = computed(() => this.red().filter(row => !row.cause).length);
  readonly from = computed(() => this.rows().at(-1)?.check.finishedAtUtc);
  readonly max = computed(() => this.rows().reduce((n, row) => Math.max(n, elapsed(row.check)), 1));
  readonly resultCount = computed(() => this.detail.hasValue()
    ? this.detail.value().suites.items.reduce((sum, item) => sum + item.total, 0) : 0);
  readonly stages = computed(() => {
    const stages = this.detail.hasValue() ? this.detail.value().check.stages : [];
    const peak = Math.max(1, ...stages.map(stage => stage.durationMs ?? 0));
    return stages.map(stage => ({ ...stage, share: 100 * (stage.durationMs ?? 0) / peak }));
  });

  readonly suite = signal('');
  readonly search = signal('');
  readonly sort = signal('total');
  readonly page = signal(1);
  readonly historyPage = signal(1);
  readonly tests = httpResource<Page<Statistics>>(() => this.route().view === 'tests' && !this.route().test ? {
    url: this.url() + '/tests', params: { page: this.page(), pageSize: 50, sort: this.sort(),
      suite: this.suite(), search: this.search().trim() },
  } : undefined);
  readonly history = httpResource<Page<Observation>>(() => this.route().test > 0
    ? { url: this.url() + '/tests/' + this.route().test + '/history', params: { page: this.historyPage(), pageSize: 60 } }
    : undefined);
  readonly describe = describe;
  readonly verdict = verdict;
  readonly elapsed = elapsed;
  readonly duration = duration;
  readonly suiteColumns = suiteColumns;
  readonly testColumns = testColumns;
  readonly findingColumns = findingColumns;
  readonly ceil = Math.ceil;
  readonly previous = (n: number) => n - 1;
  readonly next = (n: number) => n + 1;
  readonly suiteId = (row: Suite) => row.suite;
  readonly testId = (row: TestCase) => String(row.testId);
  readonly historyColumns = [
    { key: 'finishedAtUtc', header: 'Full check', role: 'identity', width: '26%' },
    { key: 'outcome', header: 'Result', role: 'state', width: '18%' },
    { key: 'durationMs', header: 'Duration', role: 'meta', width: '18%' },
    { key: 'message', header: 'Message', role: 'summary' },
  ] as const;
  readonly label = (row: TestCase) => row.name;
  readonly stamp = (row: Observation) => row.runId;
  readonly suiteTimes = computed(() => {
    const times = new Map<string, number>();
    for (const stage of this.stages()) {
      if (stage.durationMs != null) times.set(stage.name, (times.get(stage.name) ?? 0) + stage.durationMs);
    }
    return times;
  });

  constructor() {
    effect(() => {
      this.projectName();
      this.page.set(1);
      this.historyPage.set(1);
      this.search.set('');
      this.suite.set('');
    });
  }

  @HostListener('window:hashchange')
  readAddress(): void {
    this.route.set(address());
    this.historyPage.set(1);
  }

  go(view: string, run: string | null = null, test?: TestCase): void {
    replaceStudioRouteQuery({ view, run, test: test ? String(test.testId) : null, name: test?.name ?? null });
    this.readAddress();
    document.getElementById('checks-body')?.previousElementSibling?.scrollIntoView({ block: 'start' });
  }

  inspect(test: TestCase): void { this.go('tests', null, test); }
  check(id: string): void { this.go('overview', id); }
  finding(row: Finding): void { this.go('red', null, row); }

  /** Keeps `run`/`test`/`name` untouched: picking a card is independent of the other tabs' state. */
  chooseCard(key: string | null): void {
    replaceStudioRouteQuery({ card: key });
    this.readAddress();
  }

  stageTime(suite: Suite): string {
    const ms = this.suiteTimes().get(suite.suite);
    if (ms != null) return duration(ms);
    return suite.measuredMs == null ? 'Not timed' : duration(suite.measuredMs) + ' in tests';
  }

  retry(): void {
    this.checks.reload();
    this.detail.reload();
    this.findings.reload();
    this.tests.reload();
    this.cards.reload();
    this.history.reload();
  }
}
