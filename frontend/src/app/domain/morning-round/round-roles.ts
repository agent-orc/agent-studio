/** The six roles of the morning round, in the order in which they stand and speak. */
export const ROUND_ROLE_TITLES = [
  { id: 'chief-of-staff', title: 'Chief of staff' },
  { id: 'release-manager', title: 'Release manager' },
  { id: 'deployment-hosting', title: 'Deployment and hosting' },
  { id: 'quality-lead', title: 'Quality lead' },
  { id: 'review-lead', title: 'Review' },
  { id: 'cost-controller', title: 'Cost controller' },
] as const;

export type RoundRoleId = (typeof ROUND_ROLE_TITLES)[number]['id'];

/** The drawn portrait of a role; it is only ever shown through `<img>`. */
export function portraitOf(role: { readonly id: RoundRoleId }): string {
  return `assets/portraits/${role.id}.svg`;
}
