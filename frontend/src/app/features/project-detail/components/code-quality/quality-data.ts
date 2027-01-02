import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { EMPTY, expand, map, reduce, throwError } from 'rxjs';
import { routeSegmentOf } from '../../../../core/navigation/url-hash.util';
import { replaceStudioRouteQuery } from '../../../../core/navigation/studio-route';

interface Count {
  covered: number;
  total: number;
}
export type Coverage = Partial<Record<'lines' | 'branches' | 'methods' | 'changedLines', Count>>;
interface CoverageSummary {
  totals: Coverage;
}
export interface ProjectCoverage {
  measured: boolean;
  measurementCommit: string | null;
  coverageCommit: string | null;
  summary: CoverageSummary | null;
  parts: { name: string; summary: CoverageSummary }[];
  files: { path: string; counts: Coverage | null }[];
}
export interface Snapshot {
  productFiles: number;
  productLines: number;
  templateAndStyleLines: number;
  medianLinesPerFile: number;
  maxLinesPerFile: number;
  methods: number;
  medianLinesPerMethod: number;
  commentLines: number;
  duplicateLines: number;
  filesOver500Lines: number;
  methodsOver60Lines: number;
  branches: number;
  filesOver80Branches: number;
  methodsOver15Branches: number;
  methodsNestedDeeperThan4: number;
  methodsWithMoreThan7Parameters: number;
  testMethods: number;
  testFiles: number;
  testLines: number;
  skippedTests: number;
  fixedWaits: number;
  testFilesStartingAServer: number;
  testFilesWithoutVisibleCheck: number;
  emptyCatchBlocks: number;
  catchesOfAnyError: number;
  blockingWaits: number;
  sharedStaticState: number;
  suppressedWarnings: number;
  bangOperator: number;
  anyType: number;
  importantDeclarations: number;
  todoFixmeHack: number;
  coverage?: Coverage;
}
export interface Point {
  bucketStart: string;
  commit?: string | null;
  productLines: number;
  testLines: number;
  productFiles: number;
  branches: number;
  filesTooComplex: number;
  filesTooLong: number;
}
export interface Latest {
  measured: boolean;
  state: string | null;
  recordedAtUtc: string;
  commit: string;
  baseCommit: string | null;
  baseLabel: string | null;
  parts: { name: string; commit: Snapshot; base: Snapshot | null }[];
  pointsToTrouble: { metric: string; score: number }[];
  trend: Point[];
  fileCount: number;
  findingCount: number;
  changedTogetherPairs?: { fileA: string; fileB: string; part: string; coChangeCount: number }[];
  rings?: Ring[];
  coverage?: Coverage;
}
// Files and rings carry the folder key. The part summaries carry RepositoryFiles.PartLabel.
export function partLabel(key: string) {
  return key.charAt(0).toUpperCase() + key.slice(1).replaceAll('-', ' ');
}

export interface SourceFile {
  path: string;
  status?: 'New' | 'Changed' | 'Unchanged';
  part: string;
  feature: string;
  isTestFile: boolean;
  lines: number;
  branches: number;
  longestMethodLines: number;
  mostBranchesInMethod: number;
  deepestNesting: number;
  duplicateLines: number;
  changes: number;
  repairs: number;
  uses: string[];
  usedByCount: number;
  directTestCount: number;
  coverage?: Coverage;
}
interface Page {
  // Servers predating the report did not include a commit on findings.
  commit?: string;
  total: number;
  page: number;
  pageSize: number;
}
type Columns = Page & { commit: string } & { [K in keyof SourceFile]: SourceFile[K][] };
interface Ring {
  part: string;
  features: string[];
  linksToCut: {
    fromFeature: string;
    toFeature: string;
    fileCount: number;
    featuresFreed: number;
  }[];
}
export interface Dependencies {
  commit: string;
  rings: Ring[];
  baseRings: Ring[];
}
export interface Finding {
  rule: string;
  path: string;
  part: string;
  isNew: boolean;
  isFixed: boolean;
}
interface Findings extends Page {
  items: Finding[];
}

const tabs = ['Metrics', 'Code city', 'Dependencies', 'Rules', 'Trend'];
export const qualityTabs = tabs.map((label) => ({
  id: label === 'Code city' ? 'city' : label.toLowerCase(),
  label,
}));
export function address() {
  const params = new URLSearchParams(routeSegmentOf(location.hash)?.split('?')[1]);
  return {
    view: qualityTabs.find((tab) => tab.id === params.get('view'))?.id ?? 'metrics',
    question: params.get('question'),
    file: params.get('file'),
    colour: params.get('colour'),
    height: params.get('height'),
    flat: params.get('flat'),
    metric: params.get('metric'),
    part: params.get('part'),
    group: params.get('group'),
    topic: params.get('topic'),
    state: params.get('state'),
    page: Math.max(1, Number.parseInt(params.get('page') ?? '', 10) || 1),
  };
}
export type Address = ReturnType<typeof address>;
export type Query = Partial<Record<keyof Address, string | null>>;
export function navigate(view: string, query: Query) {
  replaceStudioRouteQuery({
    view,
    question: null,
    file: null,
    colour: null,
    height: null,
    flat: null,
    metric: null,
    part: null,
    group: null,
    topic: null,
    state: null,
    page: null,
    ...query,
  });
  return address();
}

function unpack(page: Columns): SourceFile[] {
  if (!page.commit) throw new Error('Missing file measurement');
  return page.path.map((path, i) => ({
    path,
    status: page.status?.[i],
    part: page.part[i],
    feature: page.feature[i],
    isTestFile: page.isTestFile[i],
    lines: page.lines[i],
    branches: page.branches[i],
    longestMethodLines: page.longestMethodLines[i],
    mostBranchesInMethod: page.mostBranchesInMethod[i],
    deepestNesting: page.deepestNesting[i],
    duplicateLines: page.duplicateLines[i],
    changes: page.changes[i],
    repairs: page.repairs[i],
    uses: page.uses[i],
    usedByCount: page.usedByCount[i],
    directTestCount: page.directTestCount[i],
  }));
}

@Injectable()
export class QualityApi {
  private readonly http = inject(HttpClient);

  private pages<T extends Page, R>(url: string, rows: (page: T) => R[], commit: string) {
    const read = (page: number) => this.http.get<T>(url, { params: { page, pageSize: 200 } });
    return read(1).pipe(
      expand((page) => {
        if (page.commit !== undefined && page.commit !== commit) {
          return throwError(() => new Error('Measurement changed'));
        }
        const more = page.page * page.pageSize < page.total;
        return more ? read(page.page + 1) : EMPTY;
      }),
      reduce((result, page) => {
        result.push(...rows(page));
        return result;
      }, [] as R[]),
    );
  }

  files(root: string, commit: string) {
    return this.pages<Columns, SourceFile>(root + '/files', unpack, commit);
  }

  findings(root: string, commit: string, fresh = false) {
    return this.pages<Findings, Finding>(
      root + '/findings' + (fresh ? '?state=new' : ''),
      (page) => page.items,
      commit,
    );
  }

  dependencies(root: string, commit: string) {
    return this.http.get<Dependencies>(root + '/dependencies').pipe(
      map((data) => {
        if (data.commit !== commit) throw new Error('Measurement changed');
        return data;
      }),
    );
  }
}
