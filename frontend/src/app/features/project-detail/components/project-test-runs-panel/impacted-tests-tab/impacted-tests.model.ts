/** Wire fields for the review feature's ImpactedTestsResponses and the shared selection audit. */
export interface ImpactedTestsCardSummary { cardKey: string; title: string; reviewedAt: string }
export interface ImpactedTestsCardList { cards: ImpactedTestsCardSummary[] }

interface ImpactedTestTypeMatch { type: string; testFileCount: number }

export interface ImpactedTestFileAudit {
  path: string;
  project: string;
  /** 1-based closest-first rank; 0 for a file that is part of the change. Shared by every file a partial class splits across. */
  order: number;
  partOfChange: boolean;
  changedSource?: boolean | null;
  selected?: boolean | null;
  estimatedSeconds: number;
  cases: number;
  matchedTypes: ImpactedTestTypeMatch[];
  classes: string[];
}

interface ImpactedTestSelectionAudit {
  /** Capped at 500; selected files get priority, listed in rank order. */
  files: ImpactedTestFileAudit[];
  /** True total even when `files` is capped. */
  totalMatchedFiles: number;
  selectedFiles?: number | null;
  selectedSeconds?: number | null;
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
  selectedPaths: string[];
}

interface ImpactedTestsRedTestLimit { limitMinutes: number; found: boolean }

export interface ImpactedTestsRedTest {
  incidentId: string;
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
  earlierRedMatched: number;
  redTests: ImpactedTestsRedTest[];
}

/** The four discrete slider stops; every value but the review's own is a calculation, not a stored one. */
export const IMPACTED_TESTS_SLIDER_STEPS = [2, 5, 10, 20] as const;
/** "Why it matches" cell text: the changed types a file names, or why it always runs. */
export function describeMatch(file: ImpactedTestFileAudit, legacy: boolean): string {
  if (file.partOfChange) {
    if (file.changedSource == null) return 'Mandatory (reason unavailable)';
    return file.changedSource ? 'Part of the change' : 'Mandatory by convention or shared class';
  }
  if (file.matchedTypes.length) {
    return file.matchedTypes
      .map(match => `Uses ${match.type} (${match.testFileCount} test ${match.testFileCount === 1 ? 'file' : 'files'})`)
      .join(', ');
  }
  return legacy ? 'From an older review' : 'Match reason unavailable';
}
