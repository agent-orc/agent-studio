import { ROUND_ROLE_TITLES, type RoundRoleId } from '../../../../domain/morning-round/round-roles';
import type { FigureId } from './round-figures';

/** One of the six roles of the round, in the order of the page. */
export interface RoundRole {
  /** Agent role id and last segment of the address. */
  readonly id: RoundRoleId;
  readonly title: string;
  /** Word in the navigation while nobody holds the role. */
  readonly short: string;
  /** Line under the name. */
  readonly line: string;
  readonly figure: FigureId;
  readonly figureLabel: string;
}

/** What the page adds to a role: line under the name and the figure it answers for. */
const DETAILS: Readonly<Record<RoundRoleId, Omit<RoundRole, 'id' | 'title'>>> = {
  'chief-of-staff': { short: 'Staff', figure: 'questions', figureLabel: 'Waiting for you',
    line: 'Orders what reaches the owner and leaves the rest out.' },
  'release-manager': { short: 'Release', figure: 'deploys', figureLabel: 'Deploys, 7 days',
    line: 'Counts deploys and never switches anything red.' },
  'deployment-hosting': { short: 'Hosting', figure: 'environments', figureLabel: 'Systems healthy',
    line: 'Knows every server by name.' },
  'quality-lead': { short: 'Quality', figure: 'bugs', figureLabel: 'Open bugs',
    line: 'Objects when a proof is missing, also to colleagues.' },
  'review-lead': { short: 'Review', figure: 'review', figureLabel: 'Wait for review',
    line: 'Measures waiting time.' },
  'cost-controller': { short: 'Cost', figure: 'quota', figureLabel: 'Weekly quota used',
    line: 'Says what is measured and what is calculated.' },
};

/** The team of the round, in its order. */
export const ROUND_ROLES: readonly RoundRole[] = ROUND_ROLE_TITLES.map(role => ({ ...role, ...DETAILS[role.id] }));
