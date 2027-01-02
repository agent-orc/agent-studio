/** The structure of a card's change (AGT-5862), `GET /api/tasks/{id}/code-structure`. Null means not measured. */
export interface CardStructureView {
  delivery: 'ready' | 'none' | 'unavailable';
  headSha: string | null;
  measurement: CardMeasuredAt | null;
  coverage: CardMeasuredAt | null;
  parts: CardPart[];
  links: CardPartLink[];
  files: CardPartFile[];
  /** Changed tests, documents and other files that belong to no part. */
  otherFiles: number;
  created: CardNewThing[];
  /** Files whose change is too large to look for new things. */
  unreadFiles: number;
}

interface CardMeasuredAt { commit: string; at: string; olderThanChange: boolean }

export interface CardPart {
  id: string;
  name: string;
  area: 'interface' | 'server';
  files: number;
  added: number;
  removed: number;
  coveredLines: number | null;
  lines: number | null;
}

/** Files of `from` use files of `to` this many times. */
export interface CardPartLink { from: string; to: string; uses: number }

export interface CardPartFile {
  path: string;
  part: string;
  deleted: boolean;
  /** Templates and styles are not measured. */
  isCode: boolean;
  coveredLines: number | null;
  lines: number | null;
  branches: number | null;
  changes: number | null;
  usedBy: number | null;
}

export type CardNewThingKind = 'address' | 'selector' | 'setting' | 'type';

interface CardNewThing { kind: CardNewThingKind; name: string; path: string; line: number }
