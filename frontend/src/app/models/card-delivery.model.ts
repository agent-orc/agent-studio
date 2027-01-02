/** `GET /api/tasks/{id}/details/delivery` (AGT-5864). A missing value means that no record holds it. */
export interface CardDelivery {
  document: boolean;
  integrationBranch: string;
  deliveredAt?: string | null;
  integrationStatus?: string | null;
  merge?: { at?: string | null; sha?: string | null; throughKey?: string | null } | null;
  /** Missing when the project has no full check. */
  fullCheck?: { state: 'green' | 'red' | 'running' | 'waiting'; at?: string | null } | null;
  /** The card itself first, then its repair cards. */
  lanes: CardDeliveryLane[];
  /** Missing when the project records no deploys. */
  deploys?: CardDeliveryDeploys | null;
}

export interface CardDeliveryLane {
  key: string;
  title: string;
  repair: boolean;
  attempts: { number: number; startedAt: string; endedAt?: string | null; status: string }[];
  reviews: { number: number; startedAt?: string | null; endedAt?: string | null; outcome?: string | null }[];
  stops: CardDeliveryStop[];
}

export interface CardDeliveryStop {
  at: string;
  deliverySha?: string | null;
  developSha?: string | null;
  files?: string[] | null;
  /** At most six keys; `moreCards` counts the rest. */
  changedBy?: string[] | null;
  moreCards: number;
}

interface CardDeliveryDeploys {
  live: boolean;
  liveId?: string | null;
  next?: { containsCard: boolean; waiting?: number | null } | null;
  /** Newest first. */
  items: CardDeliveryDeploy[];
}

export interface CardDeliveryDeploy {
  id: string;
  name: string;
  startedAt: string;
  liveSince?: string | null;
  outcome: string;
  cards?: number | null;
  fullCheck?: 'green' | 'red' | 'running' | null;
  switchSeconds?: number | null;
  containsCard: boolean;
}
