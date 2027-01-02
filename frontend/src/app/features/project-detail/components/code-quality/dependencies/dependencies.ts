import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { partLabel, type Query } from '../quality-data';
import type { Dependencies, Latest, SourceFile } from '../quality-data';

function matrix(files: SourceFile[], ring: string[]) {
  const nodes = new Map(files.map((file) => [file.path, file.feature]));
  const weights = new Map<string, Map<string, number>>();
  const degree = new Map<string, number>();
  for (const file of files) {
    const from = file.feature;
    const links = weights.get(from) ?? new Map<string, number>();
    weights.set(from, links);
    const targets = new Set(file.uses.map((path) => nodes.get(path)));
    for (const to of targets) {
      if (!to || to === from) continue;
      const existing = links.get(to) ?? 0;
      links.set(to, existing + 1);
      if (existing) continue;
      degree.set(from, (degree.get(from) ?? 0) + 1);
      degree.set(to, (degree.get(to) ?? 0) + 1);
    }
  }
  const inRing = new Set(ring);
  const names = [...weights.keys()]
    .sort(
      (a, b) =>
        Number(inRing.has(b)) - Number(inRing.has(a)) ||
        (degree.get(b) ?? 0) - (degree.get(a) ?? 0) ||
        a.localeCompare(b),
    )
    .slice(0, 44);
  const rows = names.map((from) => ({
    from,
    cells: names.map((to) => {
      const count = weights.get(from)?.get(to) ?? 0;
      const reverse = weights.get(to)?.get(from) ?? 0;
      return {
        to,
        count,
        reverse,
        shade: Math.min(42, 5 + 4 * Math.log2(1 + count)),
        detail:
          from +
          ' → ' +
          to +
          ' · ' +
          count +
          ' files. ' +
          to +
          ' → ' +
          from +
          ' · ' +
          reverse +
          ' files.',
      };
    }),
  }));
  return { names, rows };
}

@Component({
  selector: 'app-quality-dependencies',
  imports: [SegmentedControlComponent],
  templateUrl: './dependencies.html',
  styleUrl: './dependencies.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DependenciesComponent {
  readonly city = output<Query>();
  readonly data = input.required<Latest>();
  readonly graph = input.required<Dependencies>();
  readonly files = input.required<SourceFile[]>();
  readonly part = input.required<string | null>();
  readonly choose = output<string>();
  readonly detail = signal<{ part: string; from: string; to: string } | null>(null);
  readonly products = computed(() =>
    this.files().filter(
      (file) => !file.isTestFile && !!file.feature && !/[.](html|scss)$/i.test(file.path),
    ),
  );
  readonly parts = computed(() => {
    const sets = new Map<string, Set<string>>();
    for (const file of this.products()) {
      const names = sets.get(file.part) ?? new Set<string>();
      names.add(file.feature);
      sets.set(file.part, names);
    }
    return [...sets]
      .filter(([, names]) => names.size >= 2)
      .map(([name, names]) => ({ value: name, label: partLabel(name), total: names.size }));
  });
  readonly selected = computed(
    () => this.parts().find((p) => p.value === this.part()) ?? this.parts()[0],
  );
  readonly ring = computed(() => this.graph().rings.find((r) => r.part === this.selected()?.value));
  readonly size = computed(() => this.ring()?.features.length ?? 0);
  readonly summary = computed(() => {
    const statement = 'features depend on each other in one ring';
    const ring = this.ring();
    if (!this.data().baseCommit || !ring || ring.features.length < 2) return statement + '.';
    const previous = this.graph().baseRings.find((r) => r.part === ring.part);
    const added = ring.features.filter((name) => !previous?.features.includes(name));
    const change = added.length ? added.join(', ') + ' new' : 'no new features';
    return statement + ', with ' + change + ' since ' + this.data().baseLabel + '.';
  });
  readonly grid = computed(() =>
    matrix(
      this.products().filter((file) => file.part === this.selected()?.value),
      this.ring()?.features ?? [],
    ),
  );
  readonly description = computed(() => {
    const detail = this.detail();
    if (!detail || detail.part !== this.selected()?.value) return '';
    const row = this.grid().rows.find((item) => item.from === detail.from);
    const cell = row?.cells.find((item) => item.to === detail.to);
    return cell && (cell.count || cell.reverse) ? cell.detail : '';
  });
  readonly cuts = computed(() => {
    let left = this.size();
    return (
      this.ring()?.linksToCut.map((cut) => {
        left -= cut.featuresFreed;
        return { ...cut, remaining: left < 2 ? 0 : left };
      }) ?? []
    );
  });
}
