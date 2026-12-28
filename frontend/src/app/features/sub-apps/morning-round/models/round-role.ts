import type { FigureId } from './round-figures';

/** One of the six roles of the round, in the order of the page. */
export interface RoundRole {
  /** Agent role id and last segment of the address. */
  readonly id: string;
  readonly title: string;
  /** Word in the navigation while nobody holds the role. */
  readonly short: string;
  /** Line under the name. */
  readonly line: string;
  readonly figure: FigureId;
  readonly figureLabel: string;
}

/** The team of the round: order, line under the name and the figure each role answers for. */
export const ROUND_ROLES: readonly RoundRole[] = [
  { id: 'chief-of-staff', title: 'Chief of staff', short: 'Staff', figure: 'questions', figureLabel: 'Waiting for you',
    line: 'Orders what reaches the owner and leaves the rest out.' },
  { id: 'release-manager', title: 'Release manager', short: 'Release', figure: 'deploys', figureLabel: 'Deploys, 7 days',
    line: 'Counts deploys and never switches anything red.' },
  { id: 'deployment-hosting', title: 'Deployment and hosting', short: 'Hosting', figure: 'environments', figureLabel: 'Systems healthy',
    line: 'Knows every server by name.' },
  { id: 'quality-lead', title: 'Quality lead', short: 'Quality', figure: 'bugs', figureLabel: 'Open bugs',
    line: 'Objects when a proof is missing, also to colleagues.' },
  { id: 'review-lead', title: 'Review', short: 'Review', figure: 'review', figureLabel: 'Wait for review',
    line: 'Measures waiting time.' },
  { id: 'cost-controller', title: 'Cost controller', short: 'Cost', figure: 'quota', figureLabel: 'Weekly quota used',
    line: 'Says what is measured and what is calculated.' },
];

/** The drawn portrait of a role; it is only ever shown through `<img>`. */
export function rolePortrait(role: RoundRole): string {
  return `assets/portraits/${role.id}.svg`;
}
