import { DatePipe } from '@angular/common';
import { httpResource } from '@angular/common/http';
import {
  ChangeDetectionStrategy,
  Component,
  HostListener,
  computed,
  input,
  output,
  inject,
  signal,
} from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import { PaneTabsComponent } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import { CityComponent } from './city/city';
import { MetricsComponent } from './metrics/metrics';
import { DependenciesComponent } from './dependencies/dependencies';
import { RulesComponent } from './rules/rules';
import { TrendComponent } from './trend/trend';
import {
  QualityApi,
  address,
  navigate,
  qualityTabs,
  type Latest,
  type ProjectCoverage,
  type Query,
} from './quality-data';

@Component({
  selector: 'app-code-quality',
  imports: [
    DatePipe,
    LoadingSurfaceComponent,
    PaneTabsComponent,
    CityComponent,
    MetricsComponent,
    DependenciesComponent,
    RulesComponent,
    TrendComponent,
  ],
  providers: [QualityApi],
  templateUrl: './code-quality.html',
  styleUrl: './code-quality.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CodeQualityComponent {
  private readonly api = inject(QualityApi);
  readonly followUp = output<{ title: string; prefill: string }>();
  readonly projectName = input.required<string>();
  readonly root = computed(
    () => '/api/projects/' + encodeURIComponent(this.projectName()) + '/code-quality',
  );
  readonly route = signal(address());
  readonly tabs = qualityTabs;
  readonly latest = httpResource<Latest>(() => this.root() + '/latest');
  private readonly measurement = computed(() =>
    this.latest.hasValue() ? this.latest.value() : null,
  );
  private readonly request = computed(() => {
    const data = this.measurement();
    return data?.measured ? { root: this.root(), commit: data.commit } : undefined;
  });
  // Filter and disclosure URLs change frequently. Only the view can change which resources we need.
  private readonly view = computed(() => this.route().view);
  private readonly fileRequest = computed(() =>
    this.view() === 'trend' ? undefined : this.request(),
  );
  private readonly graphRequest = computed(() =>
    ['dependencies', 'rules'].includes(this.view()) ? this.request() : undefined,
  );
  private readonly findingRequest = computed(() => {
    const request = this.request();
    if (!request || !['city', 'rules'].includes(this.view())) return undefined;
    return { ...request, fresh: this.view() === 'city' };
  });
  private readonly coverageRequest = computed(() =>
    ['metrics', 'rules'].includes(this.view()) ? this.request() : undefined,
  );
  private readonly coverage = httpResource<ProjectCoverage>(() => {
    const request = this.coverageRequest();
    return request ? request.root + '/coverage' : undefined;
  });
  private readonly matched = computed(() => {
    const commit = this.request()?.commit.toLowerCase();
    const run = this.coverage.hasValue() ? this.coverage.value() : null;
    return commit &&
      run?.measured &&
      run.coverageCommit?.toLowerCase() === commit &&
      run.measurementCommit?.toLowerCase() === commit
      ? run
      : null;
  });
  readonly report = computed(() => {
    const data = this.measurement();
    const run = this.matched();
    if (!data || !run?.summary) return data;
    const totals = new Map(run.parts.map((part) => [part.name, part.summary.totals]));
    return {
      ...data,
      coverage: run.summary.totals,
      parts: data.parts.map((part) => ({
        ...part,
        commit: { ...part.commit, coverage: totals.get(part.name) },
      })),
    };
  });
  readonly metricFiles = computed(() => {
    const files = this.files.value();
    const run = this.matched();
    if (!files || !run) return files;
    const counts = new Map(run.files.map((file) => [file.path, file.counts]));
    return files.map((file) => {
      const coverage = counts.get(file.path);
      return coverage ? { ...file, coverage } : file;
    });
  });
  readonly files = rxResource({
    params: this.fileRequest,
    stream: ({ params }) => this.api.files(params.root, params.commit),
  });
  readonly dependencies = rxResource({
    params: this.graphRequest,
    stream: ({ params }) => this.api.dependencies(params.root, params.commit),
  });
  readonly findings = rxResource({
    params: this.findingRequest,
    stream: ({ params }) => this.api.findings(params.root, params.commit, params.fresh),
  });

  @HostListener('window:hashchange')
  readAddress(): void {
    this.route.set(address());
  }

  go(view: string, updates: Query = {}): void {
    this.route.set(navigate(view, updates));
  }

  retry(): void {
    this.latest.reload();
  }
}
