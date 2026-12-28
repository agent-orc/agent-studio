/** The contract of the morning round board (`GET /api/projects/{p}/morning-round/board`). */
export type Judgement = 'good' | 'watch' | 'worse' | 'same';

interface Point { label: string; value: number }

export type Chart =
  /** `groups`: the words for highlighted and for other columns. Without any `highlighted` the last column stands out. */
  | { form: 'columns'; unit: string; points: (Point & { highlighted?: boolean })[]; goal?: Point; groups?: [string, string] }
  /** `before`: the values of last week, in the order of the points. */
  | { form: 'line'; unit: string; min: number; max: number; points: Point[]; expected?: Point[]; before?: number[]; goal?: Point }
  | { form: 'bars'; unit: string; rows: (Point & { highlighted?: boolean })[] }
  /** All numbers are percent. */
  | { form: 'meter'; limit: number; markLabel: string; rows: (Point & { mark: number })[] }
  | { form: 'grid'; all: number; open: number; goodLabel: string; openLabel: string }
  /** Oldest run first; true is green. */
  | { form: 'runs'; rows: { label: string; runs: boolean[] }[] }
  | { form: 'parts'; parts: (Point & { tone: 'good' | 'data' | 'watch' | 'quiet' })[] }
  | { form: 'deadlines'; fromUtc: string; toUtc: string; points: { atUtc: string; label: string; words: string }[]; after?: string }
  | { form: 'list'; rows: { label: string; words: string; tone: Judgement }[] };

export type ChartOf<Form extends Chart['form']> = Extract<Chart, { form: Form }>;

/** Small for a tile, large for a report. */
export type ChartSize = 'small' | 'large';

export interface Headline { value: string; words: string; compare: string; judgement: Judgement }

export interface RoundWidget {
  id: string;
  name: string;
  sentence: string;
  caption?: string;
  source: { label: string; route: string };
  headline: Headline;
  chart: Chart | null;
  asOfUtc: string;
  state: 'ready' | 'not-measured';
  /** Why there is no measurement, in plain words. */
  reason?: string;
}

export interface RoundBoardMember {
  roleId: string;
  instanceId: string | null;
  /** Three key figures. */
  key: Headline[];
  comparison: {
    /** "Today", "Yesterday", "Last week". */
    columns: [string, string, string];
    rows: { label: string; values: [string, string, string]; judgement: Judgement }[];
  };
  /** All widgets of the role. */
  widgets: RoundWidget[];
  /** The chosen widget ids. */
  overview: string;
  report: string[];
}

/** The answer of the board; `date` is the day `yyyy-MM-dd` in the workspace of the project. */
export interface RoundBoard { date: string; members: RoundBoardMember[] }
