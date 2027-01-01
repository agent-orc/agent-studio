/** AGT-5785: wire types for `/api/projects/{project}/impacted-tests/*`. Field names and casing
 * mirror `contracts/TaskServer.Contracts/ImpactedTestsEndpointContracts.cs` /
 * `ImpactedTestsContracts.cs` verbatim (the backend serialises camelCase). */
export interface ImpactedTestsCardSummary { cardKey: string; title: string; reviewedAt: string }
export interface ImpactedTestsCardList { cards: ImpactedTestsCardSummary[] }

interface ImpactedTestTypeMatch { type: string; testFileCount: number }

export interface ImpactedTestFileAudit {
  path: string;
  project: string;
  /** 1-based closest-first rank; 0 for a file that is part of the change. Shared by every file a partial class splits across. */
  order: number;
  partOfChange: boolean;
  estimatedSeconds: number;
  cases: number;
  matchedTypes: ImpactedTestTypeMatch[];
  classes: string[];
}

interface ImpactedTestSelectionAudit {
  /** Capped at 500; every `partOfChange` file first, then the rest by `order`. */
  files: ImpactedTestFileAudit[];
  /** True total even when `files` is capped. */
  totalMatchedFiles: number;
  /** True total estimated seconds across every matched file, even one `files` omits under the cap. */
  totalSeconds: number;
  /** The slider's default position — the limit the real review used. */
  timeLimitMinutes: number;
}

type ImpactedTestsAuditMode = 'structured' | 'legacy' | 'noMatch';

export interface ImpactedTestsLimitOutcome {
  limitMinutes: number;
  isReviewLimit: boolean;
  filesRun: number;
  filesMatched: number;
  filesWaiting: number;
  runSeconds: number;
  totalSeconds: number;
  earlierRedCaught: number;
}

interface ImpactedTestsRedTestLimit { limitMinutes: number; found: boolean }

export interface ImpactedTestsRedTest {
  testName: string;
  matchedFilePath: string | null;
  matchedFileOrder: number | null;
  matchedFileEstimatedSeconds: number | null;
  limits: ImpactedTestsRedTestLimit[];
}

export interface ImpactedTestsCardAudit {
  cardKey: string;
  title: string;
  mode: ImpactedTestsAuditMode;
  audit: ImpactedTestSelectionAudit | null;
  limits: ImpactedTestsLimitOutcome[];
  redTests: ImpactedTestsRedTest[];
}

/** The four discrete slider stops; every value but the review's own is a calculation, not a stored one. */
export const IMPACTED_TESTS_SLIDER_STEPS = [2, 5, 10, 20] as const;
export type ImpactedTestsSliderStep = (typeof IMPACTED_TESTS_SLIDER_STEPS)[number];

/** Nearest slider step to an arbitrary stored limit, so a limit outside {2,5,10,20} still has a home. */
export function nearestSliderStep(minutes: number): ImpactedTestsSliderStep {
  return IMPACTED_TESTS_SLIDER_STEPS.reduce((nearest, step) =>
    Math.abs(step - minutes) < Math.abs(nearest - minutes) ? step : nearest);
}

/**
 * Replays the review's own closest-first cut against a stored file list at an
 * arbitrary time limit: every `partOfChange` file, then every ranked group (by
 * `order`, ascending) whose files fit the remaining budget, skipping an
 * over-budget group but continuing to later, smaller ones. Mirrors
 * `AgentStudio.Gates.DotNetReviewCut.Selected` line for line — the backend
 * endpoint replays the same stored rows through that one function so the two
 * cannot disagree; this is the UI's read of the same documented rule, used
 * only to mark table rows, never to recompute the stat tiles (those come
 * verbatim from the endpoint's own `limits[]`).
 */
export function selectedPaths(files: readonly ImpactedTestFileAudit[], limitMinutes: number): ReadonlySet<string> {
  const selected = new Set<string>();
  const groups = new Map<number, ImpactedTestFileAudit[]>();
  for (const file of files) {
    if (file.partOfChange) { selected.add(file.path); continue; }
    const group = groups.get(file.order);
    if (group) group.push(file); else groups.set(file.order, [file]);
  }
  let remaining = limitMinutes * 60_000;
  for (const order of [...groups.keys()].sort((a, b) => a - b)) {
    const group = groups.get(order)!;
    // Round each file's own seconds-to-milliseconds conversion before summing, so the same
    // decimal values that fit exactly on the server (decimal arithmetic) fit exactly here too —
    // summing the seconds as floats first (e.g. 0.1 + 0.2) can drift past an exact millisecond
    // boundary and disagree with the server's own cut for that group.
    const cost = group.reduce((sum, file) => sum + Math.round(file.estimatedSeconds * 1000), 0);
    if (cost > remaining) continue;
    for (const file of group) selected.add(file.path);
    remaining -= cost;
  }
  return selected;
}

/** "Why it matches" cell text: the changed types a file names, or why it always runs. */
export function describeMatch(file: ImpactedTestFileAudit, legacy: boolean): string {
  if (file.partOfChange) return 'Part of the change';
  if (file.matchedTypes.length) {
    return file.matchedTypes
      .map(match => `Uses ${match.type} (${match.testFileCount} test ${match.testFileCount === 1 ? 'file' : 'files'})`)
      .join(', ');
  }
  return legacy ? 'From an older review — match detail was not recorded' : 'Matched';
}
