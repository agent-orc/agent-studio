/** AGT-5865: mirrors backend `ShortBrief`, the brief of a card in four parts for its readers. */
export interface ShortBrief {
  goal: string;
  built: string[];
  /** One line for each acceptance condition of the brief, in its order. */
  accepted: string[];
  leftOut: { line: string; key: string | null }[];
  source: 'brief' | 'model';
  writtenAt: string;
}

/** Answer of `GET` and `POST /api/tasks/{id}/short-brief`. */
export interface ShortBriefResponse {
  /** Null while there is none for the current brief. */
  brief: ShortBrief | null;
  /** The stored one describes an earlier brief. */
  changed: boolean;
  /** A requested one is being written. */
  waiting: boolean;
  /** A finished card without one; a POST asks for it. */
  canRequest: boolean;
  /** Every answer for this brief was refused. */
  gaveUp: boolean;
}
