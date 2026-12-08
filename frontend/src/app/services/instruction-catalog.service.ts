import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

/** The four instruction types of the Instructions family (Owner decision E17). */
export type InstructionType = 'prompt' | 'skill' | 'agent-doc' | 'charter';

export type InstructionOwnerSource =
  | 'prompt-companion'
  | 'owner-map'
  | 'type-default'
  | 'override'
  | 'inherited';

/** One commit that changed an instruction file; `release` is the first release tag containing it. */
export interface InstructionCommit {
  sha: string;
  committedAt: string;
  subject: string;
  release: string | null;
}

/**
 * Product state slot (AGT-4785). The backend sends null until the product
 * state service is wired in; every view renders nothing for null.
 */
export interface InstructionProductState {
  label: string;
}

export interface InstructionItem {
  id: string;
  type: InstructionType;
  name: string;
  title: string;
  description: string;
  group: string;
  path: string | null;
  owner: string | null;
  ownerTitle: string | null;
  ownerSource: InstructionOwnerSource | null;
  revision: string | null;
  lastChange: InstructionCommit | null;
  reviewStatus: string | null;
  lastReviewedAt: string | null;
  reviewFindingCount: number | null;
  isOverride: boolean;
  overrideScope: 'global' | 'project' | null;
  overrideProject: string | null;
  overrideStep: string | null;
  overrideOf: string | null;
  overrideUpdatedAt: string | null;
  productState: InstructionProductState | null;
}

export interface InstructionOwnerOption {
  id: string;
  title: string;
}

export interface InstructionHistoryStatus {
  state: 'ready' | 'pending' | 'unavailable';
  refreshedAt: string | null;
  reason: string | null;
  releasesKnown: boolean;
}

export interface InstructionCatalogResponse {
  items: InstructionItem[];
  owners: InstructionOwnerOption[];
  history: InstructionHistoryStatus;
}

export interface InstructionDetail {
  item: InstructionItem;
  content: string | null;
  contentTruncated: boolean;
  history: InstructionCommit[];
  historyStatus: InstructionHistoryStatus;
}

export interface PersonaInstructionRead {
  item: InstructionItem;
  reason: string;
}

export interface PersonaInstructions {
  personaId: string;
  title: string;
  owned: InstructionItem[];
  reads: PersonaInstructionRead[];
  history: InstructionHistoryStatus;
}

export const INSTRUCTION_TYPE_LABELS: Readonly<Record<InstructionType, string>> = {
  prompt: 'Prompt',
  skill: 'Skill',
  'agent-doc': 'Agent doc',
  charter: 'Charter',
};

/** Read client for `/api/admin/instructions` (AGT-4787). */
@Injectable({ providedIn: 'root' })
export class InstructionCatalogService {
  private readonly http = inject(HttpClient);
  private readonly base = '/api/admin/instructions';

  catalog(): Promise<InstructionCatalogResponse> {
    return firstValueFrom(this.http.get<InstructionCatalogResponse>(this.base));
  }

  detail(id: string): Promise<InstructionDetail> {
    return firstValueFrom(this.http.get<InstructionDetail>(`${this.base}/detail`, { params: { id } }));
  }

  persona(personaId: string): Promise<PersonaInstructions> {
    return firstValueFrom(this.http.get<PersonaInstructions>(
      `${this.base}/personas/${encodeURIComponent(personaId)}`));
  }
}

/** Commits grouped by the first release that contains them, newest group first. */
export interface InstructionReleaseGroup {
  release: string | null;
  commits: InstructionCommit[];
}

export function groupByRelease(history: readonly InstructionCommit[]): InstructionReleaseGroup[] {
  const groups = new Map<string | null, InstructionReleaseGroup>();
  for (const commit of history) {
    const group = groups.get(commit.release);
    if (group) group.commits.push(commit);
    else groups.set(commit.release, { release: commit.release, commits: [commit] });
  }
  return [...groups.values()];
}
