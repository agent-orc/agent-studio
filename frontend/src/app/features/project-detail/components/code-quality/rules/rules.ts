import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { partLabel } from '../quality-data';
import type { Address, Dependencies, Finding, Latest, Query, SourceFile } from '../quality-data';
import { coverage, percent } from '../metrics/catalog';

const rules = [
  {
    id: 'too-complex',
    label: 'File too complex',
    minutes: 60,
    gate: 'No file becomes too complex',
  },
  { id: 'file-too-long', label: 'File too long', minutes: 90, gate: 'No file becomes too long' },
  {
    id: 'no-direct-test',
    label: 'No test names it',
    minutes: 30,
    gate: 'No file without a test is added',
  },
];
const key = 'studio.code-quality.minutes';
function loadMinutes() {
  const defaults = rules.map((r) => r.minutes);
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(key) ?? 'null');
    if (Array.isArray(saved) && saved.length === defaults.length && saved.every(valid))
      return saved as number[];
  } catch {
    return defaults;
  }
  return defaults;
}
function valid(value: number) {
  return Number.isSafeInteger(value) && value >= 0 && value <= 100000;
}
const pageSize = 20;

function gates(data: Latest, graph: Dependencies, items: Finding[], paths: Map<string, SourceFile>) {
  const result = rules.map((rule) => {
    const gate = { id: rule.id, name: rule.gate };
    if (!data.baseCommit) return { ...gate, met: null, value: 'No base' };
    const findings = items.filter((f) => f.rule === rule.id && f.isNew && !f.isFixed);
    const addedFiles = rule.id === 'no-direct-test';
    if (addedFiles && findings.some((f) => !paths.get(f.path)?.status))
      return { ...gate, met: null, value: 'not measured' };
    const added = addedFiles
      ? findings.filter((f) => paths.get(f.path)?.status === 'New').length
      : findings.length;
    return {
      ...gate,
      met: added === 0,
      value: String(added) + ' new',
    };
  });
  const changed = percent(coverage(data).changedLines);
  result.push({
    id: 'changed-lines',
    name: 'Tests run 80 % of the changed lines',
    met: changed == null ? null : changed >= 80,
    value:
      changed == null
        ? 'not measured'
        : changed.toLocaleString('en-US', { maximumFractionDigits: 2 }) + ' %',
  });
  for (const ring of graph.rings) {
    if (ring.features.length < 2) continue;
    const previous = graph.baseRings.find((r) => r.part === ring.part)?.features.length ?? 0;
    result.push({
      id: 'ring:' + ring.part,
      name: partLabel(ring.part) + ' ring does not grow',
      met: data.baseCommit ? ring.features.length <= previous : null,
      value: (data.baseCommit ? previous + ' → ' : '') + ring.features.length + ' features',
    });
  }
  return result;
}

@Component({
  selector: 'app-quality-rules',
  imports: [DecimalPipe, SegmentedControlComponent, StatusIndicatorComponent],
  templateUrl: './rules.html',
  styleUrl: './rules.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RulesComponent {
  readonly city = output<Query>();
  readonly data = input.required<Latest>();
  readonly graph = input.required<Dependencies>();
  readonly items = input.required<Finding[]>();
  readonly files = input.required<SourceFile[]>();
  readonly route = input.required<Address>();
  readonly changeQuery = output<Query>();
  readonly minutes = signal(loadMinutes());
  readonly localOnly = signal(false);
  readonly rules = rules;
  readonly gates = computed(() => gates(this.data(), this.graph(), this.items(), this.paths()));
  readonly current = computed(() => this.items().filter((f) => !f.isFixed));
  readonly fresh = computed(() => this.current().filter((f) => f.isNew));
  readonly options = computed(() => [
    { value: 'new', label: 'New ' + this.fresh().length },
    { value: 'fixed', label: 'Fixed ' + (this.items().length - this.current().length) },
    { value: 'all', label: 'All ' + this.items().length },
  ]);
  readonly effort = computed(() => {
    const days = (rows: Finding[]) =>
      rules.reduce(
        (total, rule, i) =>
          total + rows.filter((f) => f.rule === rule.id).length * this.minutes()[i],
        0,
      ) / 480;
    return { total: days(this.current()), added: days(this.fresh()) };
  });
  readonly state = computed(
    () =>
      this.options().find((o) => o.value === this.route().state)?.value ??
      (this.data().baseCommit ? 'new' : 'all'),
  );
  readonly matches = computed(() => {
    if (this.state() === 'new') return this.fresh();
    if (this.state() === 'fixed') return this.items().filter((f) => f.isFixed);
    return this.items();
  });
  readonly pages = computed(() => Math.max(1, Math.ceil(this.matches().length / pageSize)));
  readonly page = computed(() => Math.min(this.pages(), this.route().page));
  readonly paths = computed(() => new Map(this.files().map((f) => [f.path, f])));
  readonly rows = computed(() => {
    const start = (this.page() - 1) * pageSize;
    return this.matches()
      .slice(start, start + pageSize)
      .map((item) => ({
        ...item,
        file: this.paths().get(item.path),
        label: rules.find((r) => r.id === item.rule)?.label ?? item.rule,
      }));
  });

  save(index: number, field: HTMLInputElement): void {
    const value = field.valueAsNumber;
    if (!valid(value)) {
      field.value = String(this.minutes()[index]);
      return;
    }
    const next = this.minutes().map((minutes, i) => (i === index ? value : minutes));
    this.minutes.set(next);
    try {
      localStorage.setItem(key, JSON.stringify(next));
      this.localOnly.set(false);
    } catch {
      this.localOnly.set(true);
    }
  }
}
