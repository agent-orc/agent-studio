import type { CardFiguresView } from '../../../../../models/card-figures.model';

/** A delivered and merged card with every figure, as the server returns it. */
export function cardFigures(overrides: Partial<CardFiguresView> = {}): CardFiguresView {
  return {
    revision: 'figures-1',
    code: { files: 85, added: 1922, removed: 101, kinds: [
      { kind: 'interface', files: 41 }, { kind: 'server', files: 23 }, { kind: 'tests', files: 15 }, { kind: 'other', files: 6 }] },
    tests: { delivery: 'ready', newTests: 30, tests: 118, kinds: [
      { kind: 'server', newTests: 17 }, { kind: 'browser', newTests: 4 }, { kind: 'interface', newTests: 9 }],
    check: { result: 'passed', branch: 'develop', round: null } },
    coverage: { measured: true, coveredLines: 1476, lines: 1800, files: 41, kinds: [
      { kind: 'server', coveredLines: 903, lines: 1050 }, { kind: 'interface', coveredLines: 573, lines: 750 }] },
    delivery: { state: 'merged', branch: 'develop', since: '2026-12-28T11:58:00Z', document: false, deploys: true, nothingToMerge: false, stops: 2 },
    cost: { started: true, costUsd: 11.82, complete: true, runs: [7.9, 2.31, 1.02], otherUsd: 0.59 },
    time: { seconds: 55_080, open: true, totals: [{ phase: 'building', seconds: 14_400 }, { phase: 'review', seconds: 7_200 },
      { phase: 'waiting', seconds: 29_880 }, { phase: 'waits-for-you', seconds: 3_600 }] },
    ...overrides,
  };
}

/** A card before its first run: nothing is delivered, checked or spent. */
export function emptyCardFigures(overrides: Partial<CardFiguresView> = {}): CardFiguresView {
  return cardFigures({
    revision: 'figures-0', code: null,
    tests: { delivery: 'none', newTests: null, tests: 0, kinds: [], check: null },
    coverage: { measured: true, coveredLines: 0, lines: 0, files: 0, kinds: [] },
    delivery: { state: 'none', branch: 'develop', since: null, document: false, deploys: true, nothingToMerge: false, stops: 0 },
    cost: { started: false, costUsd: null, complete: true, runs: [], otherUsd: 0 }, time: null, ...overrides,
  });
}
