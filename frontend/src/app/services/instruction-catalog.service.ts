import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import type { ProductStateAvailability, ProductStateEntry } from '../models/product-state.model';

/** The four instruction types of the Instructions family (Owner decision E17). */
export type InstructionType = 'prompt' | 'skill' | 'agent-doc' | 'charter';

export type InstructionOwnerSource =
  | 'prompt-companion'
  | 'owner-map'
  | 'type-default'
  | 'override'
  | 'inherited'
  | 'package';

/** One commit that changed an instruction file; `release` is the first release tag containing it. */
export interface InstructionCommit {
  sha: string;
  committedAt: string;
  subject: string;
  release: string | null;
}

/** Where a version comes from: kept prompt number, Git commit count, charter revision, content digest or package version (AGT-5118). */
export type InstructionVersionSource = 'kept' | 'git' | 'revision' | 'digest' | 'package';

/** The version the Version column shows; `id` is the full digest, commit or revision. */
interface InstructionVersion {
  label: string;
  id: string;
  source: InstructionVersionSource;
}

/** Where the product states of the catalogue come from (AGT-4817); null without a Studio source project. */
export interface InstructionProductStateStatus {
  project: string;
  availability: ProductStateAvailability;
  detail: string | null;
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
  /** Optional during rolling frontend/backend upgrades. */
  version?: InstructionVersion | null;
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
  /** AGT-4785 product state of the repository file; null for overrides and without a Studio source project. */
  productState: ProductStateEntry | null;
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
  productStates: InstructionProductStateStatus | null;
}

export interface InstructionDetail {
  item: InstructionItem;
  content: string | null;
  contentTruncated: boolean;
  history: InstructionCommit[];
  historyStatus: InstructionHistoryStatus;
}

interface TeamMemberInstructionRead {
  item: InstructionItem;
  reason: string;
}

export interface TeamMemberInstructions {
  teamMemberId: string;
  title: string;
  owned: InstructionItem[];
  reads: TeamMemberInstructionRead[];
  history: InstructionHistoryStatus;
}

export const INSTRUCTION_TYPE_LABELS: Readonly<Record<InstructionType, string>> = {
  prompt: 'Prompt',
  skill: 'Skill',
  'agent-doc': 'Agent doc',
  charter: 'Charter',
};

/** Global instructions and overrides for the same scope as the Instructions view. */
export function instructionsInProject(items: readonly InstructionItem[], project: string | null): readonly InstructionItem[] {
  return project
    ? items.filter(item => item.overrideScope !== 'project'
      || item.overrideProject?.localeCompare(project, undefined, { sensitivity: 'accent' }) === 0)
    : items;
}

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

  teamMember(teamMemberId: string): Promise<TeamMemberInstructions> {
    return firstValueFrom(this.http.get<TeamMemberInstructions>(
      `${this.base}/team-members/${encodeURIComponent(teamMemberId)}`));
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
