import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import type { Latest, Point } from '../quality-data';
import { ratio } from '../metrics/catalog';

const series: { title: string; read: (p: Point) => number | null }[] = [
  { title: 'Lines of product code', read: (p) => p.productLines },
  { title: 'Lines of test code', read: (p) => p.testLines },
  { title: 'Files that are too complex', read: (p) => p.filesTooComplex },
  { title: 'Files that are too long', read: (p) => p.filesTooLong },
  { title: 'Complexity per 100 lines', read: (p) => ratio(100 * p.branches, p.productLines) },
  { title: 'Lines per file', read: (p) => ratio(p.productLines, p.productFiles) },
];
function growth(first: number, last: number) {
  return first ? (100 * (last - first)) / first : null;
}
function compare(first: Point, last: Point) {
  const size = growth(first.productLines, last.productLines);
  const complexity = growth(first.filesTooComplex, last.filesTooComplex);
  const describe = (v: number | null, start: number, end: number) =>
    v === null
      ? 'went from ' + start + ' to ' + end
      : v === 0
        ? 'stayed level'
        : (v > 0 ? 'grew by ' : 'fell by ') +
          Math.abs(v).toLocaleString('en-US', { maximumFractionDigits: 1 }) +
          ' %';
  return (
    'Product code ' +
    describe(size, first.productLines, last.productLines) +
    ' and the number of complex files ' +
    describe(complexity, first.filesTooComplex, last.filesTooComplex) +
    '.'
  );
}

@Component({
  selector: 'app-quality-trend',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './trend.html',
  styleUrl: './trend.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TrendComponent {
  readonly data = input.required<Latest>();
  readonly selected = signal<string | null>(null);
  readonly points = computed(() => this.data().trend);
  readonly last = computed(() => this.points().length - 1);
  readonly active = computed(() => {
    const bucket = this.selected();
    const index = this.points().findIndex((point) => point.bucketStart === bucket);
    return index < 0 ? this.last() : index;
  });
  readonly summary = computed(() =>
    this.points().length < 2 ? '' : compare(this.points()[0], this.points()[this.last()]),
  );
  describe(title: string, index: number, value: number | null): string {
    const point = this.points()[index];
    const commit =
      point.commit || (index === this.last() ? this.data().commit : 'commit unavailable');
    return [title, point.bucketStart, commit, value ?? 'not measured'].join(', ');
  }

  readonly charts = computed(() => {
    const points = this.points();
    if (points.length < 2) return [];
    return series.map((item) => {
      const values = points.map((p) => item.read(p));
      const numbers = values.filter((n) => n != null);
      const min = Math.min(...numbers);
      const spread = Math.max(...numbers) - min;
      const dots = values.map((v, i) => ({
        bucket: points[i].bucketStart,
        v,
        x: (100 * i) / this.last(),
        y: v == null ? null : spread ? 90 - (80 * (v - min)) / spread : 50,
      }));
      const segments = dots.map((dot, i) => {
        const previous = dots[i - 1];
        return !previous || dot.y == null || previous.y == null
          ? ''
          : 'M' + previous.x + ' ' + previous.y + 'L' + dot.x + ' ' + dot.y;
      });
      return { title: item.title, values, dots, path: segments.join(' ') };
    });
  });
}
