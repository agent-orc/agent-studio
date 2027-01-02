import type { TaskDossier } from './task.model';

/** `GET /api/tasks/{id}/details/connections` (AGT-5868). Cards the person may not read are only counted. */
export interface CardConnections {
  integrationBranch: string;
  neededFirst: CardConnection[];
  buildsOn: CardConnection[];
  /** Cards that repair a stopped delivery of this card. */
  repairs: CardConnection[];
  /** Every other recorded relation. A card of a list above is not repeated. */
  others: CardConnection[];
  sameFiles: CardSameFiles;
  subCards: CardConnection[];
  hidden: number;
  branch?: string | null;
  createdAt?: string | null;
  dossier?: TaskDossier | null;
}

export interface CardConnection {
  key: string;
  /** Title and lane are missing when no card with this key exists. */
  title?: string | null;
  lane?: string | null;
  relation?: CardRelation | null;
  broughtDelivery?: boolean | null;
  /** How many files both cards changed; missing when no record holds them. */
  files?: number | null;
}

export type CardRelation = 'blockedBy' | 'blocks' | 'related' | 'supersedes' | 'supersededBy' | 'followUpOf' | 'followUp' | 'repairOf';

interface CardSameFiles {
  /** `stops`: the files of the stops at the merge. `time`: the source files, between start and merge. */
  rule: 'stops' | 'time';
  cards: CardConnection[];
  /** Files left out because more than 40 cards changed them in 60 days. */
  busyFiles: number;
  /** Why the record cannot answer. */
  gap?: 'not-started' | 'no-files' | 'no-merge-time' | null;
}
