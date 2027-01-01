import { DatePipe, DecimalPipe, NgTemplateOutlet } from '@angular/common';
import { httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, linkedSignal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/loading-surface/loading-surface.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../../components/data-grid';
import { FullCheckApi } from '../full-check-api';

interface Count { covered: number; total: number; open: number }
interface Totals { lines: Count; branches: Count; methods: Count; changedLines: Count | null }
interface Summary { totals: Totals; unmeasuredFiles: number; untestedFiles: number; below50Files: number }
interface Part { name: string; summary: Summary }
interface ChangedFile { path: string; feature: string; isNew: boolean; counts: Totals }
interface Feature { part: string; feature: string; openBranches: number }

export interface CoverageResponse {
  measured: boolean;
  state: string;
  measurementCommit: string | null;
  coverageCommit: string | null;
  measuredAtUtc: string | null;
  baseCommit: string | null;
  baseLabel: string | null;
  scheduledSuites?: string[];
  incompleteSuites: string[];
  summary: Summary | null;
  parts: Part[];
  changedFiles: ChangedFile[];
  openBranchesByFeature: Feature[];
}

const metrics = [
  { key: 'lines', header: 'Lines' },
  { key: 'branches', header: 'Branches' },
  { key: 'methods', header: 'Methods' },
  { key: 'changedLines', header: 'Changed lines' },
] as const;

@Component({
  selector: 'app-coverage-tab',
  imports: [DatePipe, DecimalPipe, NgTemplateOutlet, DataGridComponent, GridCellDirective,
    DisclosureMarkerComponent, EmptyStateComponent, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './coverage-tab.html',
  styleUrl: './coverage-tab.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CoverageTabComponent {
  private readonly api = inject(FullCheckApi);
  readonly projectName = input.required<string>();
  readonly checkCommit = input<string | null>();
  readonly coverage = httpResource<CoverageResponse>(() => this.api.root(this.projectName()) + '/code-quality/coverage');
  readonly run = computed(() => this.coverage.hasValue() ? this.coverage.value() : undefined);
  readonly metrics = metrics;
  readonly parts = computed(() => [...(this.run()?.parts ?? [])].sort((a, b) =>
    Number(a.name === 'Other parts') - Number(b.name === 'Other parts')));
  readonly files = computed(() => this.run()?.changedFiles ?? []);
  readonly expanded = linkedSignal({ source: this.projectName, computation: () => false });
  readonly visible = computed(() => this.expanded() ? this.files() : this.files().slice(0, 10));
  readonly features = computed(() => this.run()?.openBranchesByFeature.filter(row => row.openBranches > 0).slice(0, 12) ?? []);
  readonly peak = computed(() => this.features()[0]?.openBranches || 1);
  readonly different = computed(() => {
    const check = this.checkCommit()?.toLowerCase();
    const commit = this.run()?.coverageCommit?.toLowerCase();
    return check && commit && !check.startsWith(commit) && !commit.startsWith(check);
  });
  readonly base = computed(() => this.run()?.baseLabel || this.run()?.baseCommit?.slice(0, 8) || 'the last deployment');
  readonly fileCounts = ['untestedFiles', 'below50Files'] as const;
  readonly partId = (row: Part) => row.name;
  readonly fileId = (row: ChangedFile) => row.path;
  readonly featureId = (row: Feature) => JSON.stringify([row.part, row.feature]);
  readonly partColumns: GridColumn[] = [
    { key: 'name', header: 'Part', role: 'identity', width: '18%' },
    ...metrics.map(metric => ({ ...metric, role: 'meta' as const, numeric: true })),
    { key: 'untestedFiles', header: 'No test at all', role: 'meta', numeric: true },
    { key: 'below50Files', header: 'Below 50 %', role: 'meta', numeric: true },
  ];
  readonly fileColumns: GridColumn[] = [
    { key: 'path', header: 'File', role: 'identity' },
    { key: 'changedLines', header: 'Changed lines covered', width: '10.5rem', role: 'meta', numeric: true },
    { key: 'open', header: 'Open lines', width: '6rem', role: 'meta', numeric: true },
  ];
}
