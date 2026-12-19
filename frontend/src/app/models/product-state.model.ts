import type { ProductStateRelease, ProductStateValue } from '@studio/ui';

/**
 * `GET /api/product-state` (AGT-4785). Each entry is a `ProductStateValue`
 * the shared `sui-product-state-badge` renders. Contract:
 * docs/system/contracts/product-state.md.
 */
export type ProductStateAvailability = 'complete' | 'partial' | 'warming' | 'unavailable';

export interface ProductStateEntry extends ProductStateValue {
  subject: string;
  kind: 'card' | 'file' | 'document';
  title?: string | null;
  key?: string | null;
  entryPath?: string | null;
  cards?: readonly ProductStateEntry[] | null;
  files?: readonly ProductStateEntry[] | null;
}

export interface ProductEnvironment {
  id: string;
  name: string;
  kind: string;
  order: number;
  currentRelease: ProductStateRelease | null;
  liveSinceUtc: string | null;
}

export interface ProductStateResponse {
  project: string;
  availability: ProductStateAvailability;
  detail: string | null;
  computedAtUtc: string | null;
  branch: string | null;
  tip: string | null;
  environments: readonly ProductEnvironment[];
  releases: readonly ProductStateRelease[];
  cards: readonly ProductStateEntry[];
  documents: readonly ProductStateEntry[];
  paths: readonly ProductStateEntry[];
}

export interface ProductStateQuery {
  cards?: readonly string[];
  documents?: readonly string[];
  paths?: readonly string[];
  /** Also list every deploy release with its product version. */
  releases?: boolean;
}
