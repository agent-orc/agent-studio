/** What the team says about a card, `GET /api/tasks/{id}/team` (AGT-5870). Mirrors `CardTeamResponse`. */
export interface CardTeamView {
  /** Changes when a shown value changes. */
  revision: string;
  /** One per staffed role, in the order of the roles. */
  statements: CardStatement[];
  /** The verdict of the review lead on this delivery; null without one. */
  recommendation: { memberId: string; name: string; choice: 'accept' | 'reject'; at: string } | null;
  conditions: CardConditions;
  /** Oldest first. */
  rounds: CardReviewRound[];
  /** The caller may answer an objection, which needs the right to accept the card. */
  mayCheck: boolean;
}

export interface CardStatement {
  roleId: string;
  role: string;
  memberId: string;
  name: string;
  portraitUrl: string | null;
  state: 'fits' | 'objection' | 'does-not-fit' | 'waits';
  /** How many objections the state `objection` counts, else 0. */
  objections: number;
  headline: string;
  /** Lines joined by a line break. */
  text: string;
  source: { label: string; at: string | null };
  revision: string;
}

/** The acceptance conditions of the brief as the latest review of the delivery answered them. */
export interface CardConditions {
  /** False before the first review, and when the review is older than the list. */
  recorded: boolean;
  attemptId: string | null;
  round: number | null;
  at: string | null;
  items: CardCondition[];
}

export interface CardCondition {
  number: number;
  text: string;
  /** As the review left it; null when it is not recorded. */
  state: 'proven' | 'partly' | 'open' | null;
  proof: string | null;
  kind: string | null;
  reference: string | null;
  /** Why Studio set the condition to open. */
  reason: string | null;
  /** The later check that answered the objection. The entry of the review stays as it was. */
  check: { by: string; at: string; reason: string } | null;
}

export interface CardReviewRound {
  number: number;
  attemptId: string;
  result: 'passed' | 'remarks' | 'failed' | 'could-not-run';
  finishedAt: string;
  machine: string | null;
  summary: string | null;
  aspects: CardReviewAspect[];
}

export interface CardReviewAspect {
  /** `checks` is a check outside the five rows that did not pass, such as build and tests. */
  topic: 'requirements' | 'code' | 'documentation' | 'tests' | 'look' | 'checks';
  aspect: string;
  /** Null: the aspect did not apply. */
  state: 'passed' | 'remarks' | 'failed' | null;
  summary: string;
  carriedOver: boolean;
}
