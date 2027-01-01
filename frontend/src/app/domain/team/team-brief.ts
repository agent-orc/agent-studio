/**
 * The team of one workspace as `GET /api/workspaces/{id}/team-members/brief`
 * answers it. The phone (AGT-5397) and the Work tab of the Team page
 * (AGT-5418) read it.
 */

/** Why a member or the team does not work; the server names the reason as a code. */
type TeamStopReason =
  'permission-ended' | 'permission-paused' | 'permission-missing' | 'paused' | 'not-onboarded' | 'operator-stop' | 'no-members';

/** How long a renewal lasts, as the server names it. */
export type TeamPermissionDuration = '7-days' | '30-days' | '90-days' | 'until-ended';

export interface TeamFacts {
  readonly state: 'working' | 'partly-working' | 'standing-still';
  readonly since?: string;
  readonly reason?: TeamStopReason;
  readonly permissionEndsAt?: string;
  /** Absent when no member needs a permission, or when nobody works and no permission ended. */
  readonly permission?: 'valid' | 'ending' | 'ended';
  /** What a renewal gives; an older server leaves it out. */
  readonly permissionDuration?: TeamPermissionDuration;
  readonly canRenew: boolean;
  readonly members: number;
  readonly workingMembers: number;
}

export interface TeamGoal {
  readonly project: string;
  readonly projectName: string;
  readonly key: string;
  readonly title: string;
  readonly kind: 'goal' | 'limit';
  readonly state: string;
  readonly steps?: number;
  readonly stepsDone?: number;
  readonly next?: string;
  readonly waitsFor?: string;
  /** Ids of `waitsFor` in the list of open decisions: the decision record, then its cards. */
  readonly waitsForKeys?: readonly string[];
  /** The member that answers for a goal; an older server and a limit leave it out. */
  readonly responsible?: {
    readonly handle?: string | null; readonly name?: string | null; readonly role?: string | null;
    readonly filled: boolean; readonly instanceId?: string | null;
  };
  readonly since?: string;
  readonly check?: string;
  readonly threshold?: string;
  readonly trend?: string;
}

export interface TeamMember {
  readonly id: string;
  readonly name: string;
  readonly role: string;
  readonly department: string;
  readonly state: 'working' | TeamStopReason;
  readonly lastRun?: { readonly at: string; readonly text: string };
  /** The session that runs now. */
  readonly session?: { readonly at: string; readonly kind: string; readonly target?: string };
  readonly nextRunAt?: string;
  /** The chat that reaches the member; absent while it cannot answer, and from an older server. */
  readonly chat?: TeamChat;
}

export interface TeamChat {
  readonly handle: string;
  /** The project the member answers in. */
  readonly projectName: string;
}

export interface TeamTarget {
  readonly kind: 'card' | 'document' | 'goal';
  readonly title: string;
  readonly project: string;
  readonly key: string;
  /** The id in the address of a document page; only `?view=work` names it. */
  readonly id?: string;
}

export interface TeamResult {
  readonly at: string;
  /** Id of the member. */
  readonly member: string;
  readonly text: string;
  readonly target?: TeamTarget;
}

/** `GET /api/workspaces/{id}/team-members/brief`. */
export interface TeamBrief {
  readonly team: TeamFacts;
  readonly goals: readonly TeamGoal[];
  readonly members: readonly TeamMember[];
  readonly activity: readonly TeamResult[];
}

/** The answer of the server, or null when it is not a team. */
export function readTeamBrief(value: unknown): TeamBrief | null {
  const brief = value as Partial<TeamBrief> | null;
  return brief?.team && Array.isArray(brief.goals) && Array.isArray(brief.members) && Array.isArray(brief.activity)
    ? brief as TeamBrief : null;
}

/** "23 December", with the year when it is not this one. A calendar date without a time stays that date everywhere. */
export function dateText(iso: string, now: Date): string {
  const date = new Date(/^\d{4}-\d{2}-\d{2}$/.test(iso) ? `${iso}T00:00` : iso);
  if (Number.isNaN(date.getTime())) return '';
  const year = date.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' as const };
  return date.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', ...year });
}

/** "today 07:00", "yesterday 18:30", "tomorrow 07:00" or "23 December". */
export function momentText(iso: string, now: Date): string {
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return '';
  const midnight = (date: Date) => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
  const days = Math.round((midnight(at) - midnight(now)) / 86_400_000);
  const day = days === 0 ? 'today' : days === -1 ? 'yesterday' : days === 1 ? 'tomorrow' : null;
  return day ? `${day} ${at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}` : dateText(iso, now);
}

export function initial(name: string): string {
  return (Array.from(name.trim())[0] ?? '?').toUpperCase();
}
