import type { CardCheckResult, CardTestsView } from './card-tests.model';
import type { CardPhase } from '../domain/tasks/card-phase-times.model';

/** The six figures of Overview, `GET /api/tasks/{id}/figures` (AGT-5867). Null: no record holds the figure. */
export interface CardFiguresView {
  /** Changes when a shown value changes. */
  revision: string;
  /** Git facts are still read: a figure from them is null and comes with a later answer. */
  state?: 'warming';
  code: { files: number; added: number; removed: number; kinds: { kind: CardFileKind; files: number }[] } | null;
  tests: {
    delivery: CardTestsView['delivery'];
    newTests: number | null;
    /** All tests in the changed test files, the number beside the tab. */
    tests: number;
    kinds: { kind: 'server' | 'browser' | 'interface' | 'scripts'; newTests: number }[];
    /** The check after the merge (`branch`), else the latest round (`round`). */
    check: { result: CardCheckResult | null; branch: string | null; round: number | null } | null;
  } | null;
  coverage: { measured: boolean; coveredLines: number; lines: number; files: number;
    kinds: { kind: CardFileKind; coveredLines: number; lines: number }[] } | null;
  delivery: {
    state: 'none' | 'delivered' | 'merged' | 'live';
    branch: string;
    since: string | null;
    document: boolean;
    /** False for a document and for a project without deploys. */
    deploys: boolean;
    nothingToMerge: boolean;
    stops: number;
  };
  /** Null for a session that may not read the usage of a card. */
  cost: { started: boolean; costUsd: number | null; complete: boolean; runs: number[]; otherUsd: number } | null;
  /** Null while the card was never in Ready. */
  time: { seconds: number; open: boolean; totals: { phase: CardPhase; seconds: number }[] } | null;
}

export type CardFileKind = 'interface' | 'server' | 'tests' | 'other';
