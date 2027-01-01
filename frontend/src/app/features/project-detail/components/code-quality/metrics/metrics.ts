import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import {
  partLabel,
  type Address,
  type Latest,
  type Query,
  type Snapshot,
  type SourceFile,
} from '../quality-data';
import {
  catalog,
  groups,
  topics,
  evidence,
  coverage,
  tests,
  percent,
  openCount,
  type Metric,
} from './catalog';

type Value = number | null;
const display = (value: Value, isPercent = false) =>
  value == null || !Number.isFinite(value)
    ? 'not measured'
    : value.toLocaleString('en-US', { maximumFractionDigits: 2 }) + (isPercent ? ' %' : '');
function change(metric: Metric, current: Value, base: Value) {
  if (current == null || base == null || !Number.isFinite(current) || !Number.isFinite(base))
    return null;
  const delta = Number((current - base).toFixed(2));
  if (!delta) return { text: '0 unchanged', tone: '' };
  const worse = metric.direction === 'down' ? delta > 0 : delta < 0;
  const word = !metric.direction ? (delta > 0 ? 'more' : 'fewer') : worse ? 'worse' : 'better';
  return {
    text: (delta > 0 ? '+' : '') + display(delta) + (metric.percent ? ' pp' : '') + ' ' + word,
    tone: !metric.direction ? '' : worse ? 'worse' : 'better',
  };
}

function summarize(parts: Snapshot[], files?: SourceFile[]): Snapshot {
  const snapshot = { ...parts[0] };
  for (const key of Object.keys(snapshot) as (keyof Snapshot)[]) {
    if (key === 'coverage') continue;
    snapshot[key] = parts.reduce((sum, p) => sum + p[key], 0);
  }
  snapshot.maxLinesPerFile = Math.max(0, ...parts.map((p) => p.maxLinesPerFile));
  if (parts.length > 1 && files?.length) {
    const sorted = files
      .filter((f) => !/[.](html|scss)$/i.test(f.path))
      .map((f) => f.lines)
      .sort((a, b) => a - b);
    if (sorted.length)
      snapshot.medianLinesPerFile = Math.floor(
        (sorted[Math.floor((sorted.length - 1) / 2)] + sorted[Math.floor(sorted.length / 2)]) / 2,
      );
  }
  return snapshot;
}

function read(metric: Metric, s: Snapshot, files?: SourceFile[]): Value {
  if (metric.field) return s[metric.field] ?? null;
  if (metric.value) {
    const value = metric.value(s);
    return value != null && Number.isFinite(value) ? value : null;
  }
  if (!files || !metric.rank) return null;
  if (
    metric.topic === 'Coverage' &&
    (!files.length || !files.every((f) => percent(f.coverage?.lines) != null))
  )
    return null;
  const rank = metric.rank;
  return files.filter((f) => (rank(f) ?? 0) > 0).length;
}

@Component({
  selector: 'app-quality-metrics',
  imports: [DecimalPipe, DisclosureMarkerComponent],
  templateUrl: './metrics.html',
  styleUrl: './metrics.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class MetricsComponent {
  readonly city = output<Query>();
  readonly data = input.required<Latest>();
  readonly project = input.required<string>();
  readonly files = input<SourceFile[]>();
  readonly route = input.required<Address>();
  readonly changeQuery = output<Query>();
  readonly tests = computed(() => {
    const counts = coverage(this.data());
    return tests.map((t) => ({
      ...t,
      rate: percent(counts[t.key]),
      open: openCount(counts[t.key]),
    }));
  });
  readonly proof = computed(() => evidence(this.data(), this.current()));
  readonly topics = topics;
  readonly filters = ['Important', ...groups.slice(2).map((g) => g.name), 'All'];
  readonly count = catalog.length;
  readonly parts = computed(() => {
    const testsByPart = new Map<string, number>();
    for (const file of this.files() ?? []) {
      if (!file.isTestFile) continue;
      const name = partLabel(file.part);
      testsByPart.set(name, (testsByPart.get(name) ?? 0) + 1);
    }
    // Keep the snapshot counts while file details load or only product files are available.
    const parts = this.data().parts.map((part) => {
      const testFiles = testsByPart.get(part.name) ?? 0;
      if (!testsByPart.size || testFiles === part.commit.testFiles) return part;
      return { ...part, commit: { ...part.commit, testFiles } };
    });
    return parts.filter(
      (p) =>
        p.commit.productFiles ||
        p.commit.testFiles ||
        p.commit.templateAndStyleLines ||
        p.base?.productFiles ||
        p.base?.testFiles,
    );
  });
  readonly current = computed(() => this.files()?.filter((f) => !f.isTestFile));
  readonly rows = computed(() => {
    const parts = this.parts();
    const snapshot = summarize(
      parts.map((p) => p.commit),
      this.current(),
    );
    const perPart = parts.map((p) => this.current()?.filter((f) => partLabel(f.part) === p.name));
    const data = this.data();
    snapshot.coverage = coverage(data);
    const base =
      data.baseCommit && parts.length && parts.every((p) => p.base)
        ? summarize(parts.map((p) => p.base!))
        : null;
    if (base) base.coverage = coverage(data, 'base');
    const scores = this.proof().scores;
    const hasFileCoverage = this.current()?.some((f) => f.coverage);
    return catalog.map((metric) => {
      const unavailableMedian =
        parts.length > 1 &&
        (metric.field === 'medianLinesPerMethod' ||
          (metric.field === 'medianLinesPerFile' && !this.current()));
      const value = unavailableMedian ? null : read(metric, snapshot, this.current());
      const previous =
        base && (parts.length === 1 || !metric.id.startsWith('median')) ? read(metric, base) : null;
      const available =
        !!metric.rank && value != null && (metric.topic !== 'Coverage' || !!hasFileCoverage);
      return {
        ...metric,
        available,
        total: display(value, metric.percent),
        cells: parts.map((p, i) => ({
          part: p.name,
          text: display(read(metric, p.commit, perPart[i]), metric.percent),
        })),
        change: change(metric, value, previous),
        score: scores.find((s) => s.metric === metric.score)?.score,
      };
    });
  });
  readonly selected = computed(
    () => this.filters.find((name) => name === this.route().group) ?? 'Important',
  );
  readonly sections = computed(() => {
    const filter = this.selected();
    const topic = topics.find((name) => name === this.route().topic);
    return groups
      .filter((g, i) => filter === 'All' || filter === g.name || (filter === 'Important' && i < 2))
      .map((g) => ({
        ...g,
        rows: this.rows().filter(
          (m) => m.group === g.name && (!topic || topic === topics[0] || topic === m.topic),
        ),
      }))
      .filter((g) => g.rows.length);
  });
  readonly top = computed(() => {
    const metric = catalog.find((m) => m.id === this.route().metric);
    const rank = metric?.rank;
    if (!rank) return [];
    const files = metric.id === 'testFiles' ? this.files() : this.current();
    return (
      files
        ?.flatMap((f) => {
          const value = rank(f);
          if (value == null || (value <= 0 && metric.id !== 'changedLines')) return [];
          return [{ path: f.path, value, product: !f.isTestFile && /[.](cs|ts)$/i.test(f.path) }];
        })
        .sort((a, b) => b.value - a.value || a.path.localeCompare(b.path))
        .slice(0, 6) ?? []
    );
  });

  filter(query: Query): void {
    this.changeQuery.emit({ group: this.route().group, topic: this.route().topic, ...query });
  }
}
