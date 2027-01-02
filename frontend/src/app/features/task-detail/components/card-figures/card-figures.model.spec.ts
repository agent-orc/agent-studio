import { describe, expect, it } from 'vitest';
import type { CardFiguresView } from '../../../../models/card-figures.model';
import { cardFigureTiles } from './card-figures.model';
import { cardFigures, emptyCardFigures } from './testing/card-figures-fixtures';

const MODEL = 'Opus 5.6, high';
const local = { ...cardFigures().delivery, since: '2026-12-28T11:58:00' };
const tiles = (figures: CardFiguresView | null, failed = false) =>
  Object.fromEntries(cardFigureTiles(figures, failed, MODEL).map(tile => [tile.id, tile]));
const text = (figures: CardFiguresView | null, failed = false) => cardFigureTiles(figures, failed, MODEL).map(tile => `${tile.label}: ${tile.figure} / ${tile.line}`);

describe('cardFigureTiles (AGT-5867)', () => {
  it('shows the six figures with their small line', () => {
    expect(text(cardFigures({ delivery: local }))).toEqual([
      'Code: 85 files / +1,922 −101 lines',
      'Tests: 30 new tests / All checks passed on develop',
      'Test coverage: 82 % / of the lines in 41 changed files',
      'Delivery: On develop / since 28 Dec, 11:58, live with the next deploy, 2 stopped merges',
      'Cost: $11.82 / Opus 5.6, high',
      'Time: 15h 18m / since it was ready',
    ]);
  });

  it('opens the tab that holds the figure', () => {
    expect(Object.values(tiles(null)).map(tile => tile.pane)).toEqual(['code', 'tests', 'tests', 'delivery', 'cost', 'activity']);
  });

  it('shows at most four bars that add up to the figure', () => {
    const shown = tiles(cardFigures({ cost: { started: true, costUsd: 10, complete: true, runs: [4, 2, 1, 1], otherUsd: 2 } }));
    expect(shown['cost'].bars.map(bar => [bar.label, bar.value, bar.share])).toEqual(
      [['Build', '$4.00', 40], ['Repair 1', '$2.00', 20], ['Repair 2', '$1.00', 10], ['Reviews, more repairs', '$3.00', 30]]);
    for (const id of ['code', 'tests', 'cost', 'time']) {
      expect(shown[id].bars.length).toBeLessThanOrEqual(4);
      expect(shown[id].bars.reduce((sum, bar) => sum + bar.share, 0)).toBeCloseTo(100);
    }
    expect(shown['time'].bars.map(bar => [bar.label, bar.tone])).toEqual(
      [['Waiting', 'waiting'], ['Building', 'work'], ['Review', 'second'], ['Waits for you', 'waiting']]);
    expect(shown['delivery'].bars).toEqual([]);
  });

  it('says for each missing figure of a new card why it is missing', () => {
    expect(text(emptyCardFigures())).toEqual(['Code: – / No files changed yet', 'Tests: – / This card has no delivery yet.',
      'Test coverage: – / This card has no delivery yet.', 'Delivery: – / Nothing delivered yet', 'Cost: – / Not started yet', 'Time: – / It was never in Ready']);
  });

  it('never calls a figure empty that is still read', () => {
    const warming = tiles(cardFigures({ state: 'warming', code: null, tests: null, coverage: null }));
    for (const id of ['code', 'tests', 'coverage']) expect(warming[id]).toMatchObject({ figure: '–', line: 'Reading the repository…' });
    expect(tiles(null)['code'].line).toBe('Loading…');
    expect(tiles(null, true)['code'].line).toBe('The figures could not be read');
  });

  it('names a project without deploys or coverage, a hidden cost and a model without a price', () => {
    const shown = tiles(cardFigures({ cost: null, coverage: { measured: false, coveredLines: 0, lines: 0, files: 0, kinds: [] },
      delivery: { ...local, deploys: false, stops: 1 } }));
    expect([shown['cost'].line, shown['coverage'].line, shown['delivery'].line]).toEqual(
      ['Not shown for your role', 'This project measures no coverage', 'since 28 Dec, 11:58, 1 stopped merge']);
    expect(tiles(cardFigures({ cost: { ...cardFigures().cost!, complete: false } }))['cost'].line).toBe('At least: one model has no price');
  });

  it('shows the latest round while the integration branch has no check', () => {
    const check = { result: 'test-failed' as const, branch: null, round: 2 };
    expect(tiles(cardFigures({ tests: { ...cardFigures().tests!, check } }))['tests'].line).toBe('A test failed in round 2');
    expect(tiles(cardFigures({ tests: { ...cardFigures().tests!, check: null } }))['tests'].line).toBe('Not checked yet');
  });
});
