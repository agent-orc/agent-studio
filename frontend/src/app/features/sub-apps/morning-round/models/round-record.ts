/** What the routes of the morning round answer. The board of figures and charts has its own contract in `features/report-widgets`. */

export type RoundMark = 'proven' | 'derived' | 'unknown';

/** Where a text comes from: a kind such as `card` or `figure`, and its reference. */
export interface RoundSource { readonly kind: string; readonly ref: string }

/** A fact a text uses, with its value at the time of writing. */
interface RoundFact { readonly id: string; readonly value: string }

/** The fields read from a stored text (`RoundTextV1`). Its texts may hold placeholders `{f:<fact id>}`. */
export interface RoundStoredText {
  readonly writtenAtUtc: string;
  readonly say: string;
  readonly mark: RoundMark;
  readonly details: readonly string[];
  readonly sources: readonly RoundSource[];
  readonly questions: readonly {
    readonly question: string; readonly answer: string; readonly mark: RoundMark; readonly sources: readonly RoundSource[];
  }[];
  readonly decisionNotes: readonly { readonly subjectKey: string; readonly optionId: string; readonly consequence: string }[];
  readonly facts: readonly RoundFact[];
  /** Absent in a text from before AGT-5544. */
  readonly report?: {
    readonly title: string;
    readonly parts: { readonly happened: string; readonly reason: string; readonly next: string; readonly unknown: string };
  } | null;
}

export interface RoundEntry {
  readonly roleId: string;
  readonly instanceId: string | null;
  readonly state: string;
  readonly changedAtUtc: string;
  readonly reason?: string | null;
  readonly text?: RoundStoredText | null;
}

/** The answer of `GET /api/projects/{p}/morning-round`; without a stored round the date is null. */
export interface RoundAnswer { readonly date: string | null; readonly members: readonly RoundEntry[] }

interface RoundRunMember {
  readonly instanceId: string;
  readonly state: string;
  readonly finishedAtUtc: string | null;
  readonly tokens: number;
  readonly skills: readonly string[];
  readonly reason?: string | null;
}

/** One run of `GET /api/projects/{p}/morning-round/runs`, newest first. */
export interface RoundRun {
  readonly finishedAtUtc: string | null;
  readonly startedBy: { readonly kind: string; readonly name: string };
  readonly members: readonly RoundRunMember[];
}
