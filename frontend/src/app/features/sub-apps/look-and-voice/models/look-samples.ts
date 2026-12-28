/** Answers of `POST .../presentation/samples`: the member in its stored and in a draft tone. */
interface SampleAnswer {
  readonly text: string | null;
  readonly error: string | null;
}

/** The numbers, times and state words of the example facts that an answer leaves out. */
export interface SampleComparison {
  readonly sameFacts: boolean;
  readonly missingInCurrent: readonly string[];
  readonly missingInDraft: readonly string[];
}

export interface Sample {
  readonly question: string;
  readonly facts: string;
  readonly current: SampleAnswer;
  readonly draft: SampleAnswer;
  /** Null when one of the two answers is missing. */
  readonly comparison: SampleComparison | null;
}

export interface SampleResult {
  readonly tokens: number;
  readonly samples: readonly Sample[];
}

const FAILURES: Readonly<Record<string, string>> = {
  'time-limit': 'No answer within 60 seconds.',
  'no-quota': 'No answer. The quota of the model is used up.',
  'no-host': 'No answer. No host can run this model now.',
};

/** Why there is no answer, for the place where it would stand. */
export function failureText(error: string | null): string {
  return FAILURES[error ?? ''] ?? 'No answer. The model failed.';
}

/** What a comparison found, one sentence for each answer that leaves something out. */
export function missingText({ missingInCurrent, missingInDraft }: SampleComparison): string {
  return [['As today', missingInCurrent] as const, ['New tone', missingInDraft] as const]
    .filter(([, missing]) => missing.length)
    .map(([answer, missing]) => `${answer} leaves out: ${missing.join(', ')}.`)
    .join(' ');
}
