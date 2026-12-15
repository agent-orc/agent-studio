/**
 * AGT-4977 (owner decision E55): the consequences of a watched change, shown before it is
 * saved. The save sends the preview id in `X-Change-Preview`; its change record stores the
 * preview as `consequencesShown`.
 */
export const CHANGE_PREVIEW_URL = '/api/changes/preview';
const CHANGE_PREVIEW_HEADER = 'X-Change-Preview';

interface ChangeUser { kind: string; id: string; label: string; detail?: string | null; lastReadUtc?: string | null }
interface ChangeRelation { kind: string; holder: string; subject: string; team: string; text: string }
interface ChangeCard { project: string; key: string; title: string; state: string; reason: 'claimed' | 'waiting' | string }
interface ChangeDecision { id: string; question: string; atUtc: string }
interface ChangeCost { beforeUsd: number; afterUsd: number; basis: string }
interface ChangeLimit { code: string; message: string; memberIds: string[] }

export interface ChangePreview {
  id: string;
  kind: string;
  objectId: string;
  action: string | null;
  atUtc: string;
  usedBy: ChangeUser[];
  unheldRelations: ChangeRelation[];
  openCards: ChangeCard[];
  runningDecisions: ChangeDecision[];
  weeklyCost: ChangeCost | null;
  violations: ChangeLimit[];
  blocked: boolean;
  /** A retirement's possible successors: serving members of the same Agent role in its team (AGT-4984). */
  successors?: ChangeUser[];
}

/** AGT-4984: a holder for one relation or decision right of a retiring member, or null to leave it empty. */
export interface RelationChoice { team: string; kind: string; subject: string; newHolder: string | null }

export interface ChangePreviewRequest {
  /** The version set kind: team, team-member, agent-role, goal, prompt, skill, rule or owner-preference. */
  kind: string;
  id: string;
  workspaceId?: string;
  /** Binds a chat confirmation to the proposal that requested this preview. */
  chatProposalId?: string;
  change?: {
    action?: 'settings' | 'retire' | 'adopt' | 'publish' | 'hire' | 'edit';
    modelCategory?: string | null;
    resetModelCategory?: boolean;
    definition?: unknown;
    shortlistId?: string;
    candidate?: string;
    /** A team draft loaded from a template; its fixed limits come from the template check. */
    templateDraft?: boolean;
    /** A retirement's successor (instance id) and relation choices; its fixed limits are checked with them. */
    successor?: string | null;
    relations?: RelationChoice[];
  };
}

/** The header that ties a save to the preview it showed; empty without a preview. */
export function changePreviewHeaders(previewId: string | null | undefined): Record<string, string> {
  return previewId ? { [CHANGE_PREVIEW_HEADER]: previewId } : {};
}

const costBases: Record<string, string> = {
  measured: 'Measured spend of the last four weeks',
  'hire-estimate': 'Estimate at hiring',
  allowance: 'Weekly token allowance at list price',
  'price-unknown': 'The new model has no list price; the cost is shown unchanged',
  inactive: 'An inactive team member has no weekly cost',
  team: 'Sum of the team members',
  'candidate-estimate': "The candidate's estimated weekly cost added",
};

export function costBasisLabel(basis: string): string {
  return costBases[basis] ?? basis;
}

const userKinds: Record<string, string> = {
  'team-member': 'Team member',
  'pipeline-step': 'Pipeline step',
  'team-template': 'Team template',
  relation: 'Relation',
  goal: 'Goal',
  'decision-right': 'Decision right',
  team: 'Team',
};

export function changeUserKind(kind: string): string {
  return userKinds[kind] ?? kind;
}
