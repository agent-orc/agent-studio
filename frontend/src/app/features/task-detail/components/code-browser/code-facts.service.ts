import { httpResource } from '@angular/common/http';
import { Injectable, computed, signal } from '@angular/core';

/** `GET /code-quality/files?path=`: one value per file in each column. */
interface FileMeasurement {
  readonly measured?: boolean;
  readonly commit?: string;
  readonly path?: readonly string[];
  readonly changes?: readonly number[];
  readonly usedByCount?: readonly number[];
}

interface CoverageMeasurement {
  readonly measured?: boolean;
  readonly coverageCommit?: string | null;
  readonly files?: readonly { path: string; counts: { lines?: { covered: number; total: number } } | null }[];
}

/** One measured fact about a file and the commit it was measured on. */
interface CodeFact {
  readonly text: string;
  readonly source: string;
}

/** What the last measurements say about the open file. A fact that was not measured is null. */
@Injectable()
export class CodeFactsService {
  readonly project = signal('');
  readonly path = signal<string | null>(null);

  private readonly root = computed(() => `/api/projects/${encodeURIComponent(this.project())}/code-quality`);
  private readonly measurement = httpResource<FileMeasurement>(() => this.project() && this.path()
    ? { url: `${this.root()}/files`, params: { path: this.path()!, pageSize: 1 } } : undefined);
  private readonly coverageFiles = httpResource<CoverageMeasurement>(() => this.project() && this.path()
    ? `${this.root()}/coverage` : undefined);

  readonly coverage = computed<(CodeFact & { percent: number }) | null>(() => {
    const measured = this.coverageFiles.hasValue() ? this.coverageFiles.value() : null;
    const lines = measured?.files?.find?.(file => file.path === this.path())?.counts?.lines;
    if (!lines?.total) return null;
    // Rounded down, so "100 %" always means every line.
    const percent = Math.floor(lines.covered / lines.total * 100);
    return { percent, text: `${percent} % of ${count(lines.total, 'line')} ${lines.total === 1 ? 'has' : 'have'} a test`,
      source: source(measured?.coverageCommit) };
  });
  readonly changes = computed(() => this.fact('changes', value => `${count(value, 'change')} in 60 days`));
  readonly usedBy = computed(() => this.fact('usedByCount', value => `used by ${count(value, 'file')}`));

  private fact(column: 'changes' | 'usedByCount', text: (value: number) => string): CodeFact | null {
    const measured = this.measurement.hasValue() ? this.measurement.value() : null;
    const value = measured?.path?.[0] === this.path() ? measured?.[column]?.[0] : undefined;
    return typeof value === 'number' ? { text: text(value), source: source(measured?.commit) } : null;
  }
}

function count(value: number, noun: string): string {
  return `${value.toLocaleString('en-US')} ${noun}${value === 1 ? '' : 's'}`;
}

function source(commit: string | null | undefined): string {
  return commit ? `Measured on commit ${commit.slice(0, 10)}` : 'The measured commit is not recorded';
}
