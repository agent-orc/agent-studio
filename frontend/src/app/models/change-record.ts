/**
 * The fields of a change record (`GET /api/decision-records/changes`) the Work
 * area reads. `features/decision-records` has no public entry and is frozen
 * while the team-member cards run, so the Work area reads the wire shape here.
 */
export interface ChangeRecordEntry {
  readonly decisionId: string;
  readonly kind: 'change' | 'team-change' | string;
  readonly question: string;
  readonly atUtc: string;
  readonly actorKind: string;
  readonly actor: string;
  readonly change: { readonly objectKind: string } | null;
  readonly effect?: { readonly state: 'measuring' | 'still-measuring' | 'closed' } | null;
}

/** "team-member" -> "Team member": a readable word for a record's slug. */
export function slugLabel(slug: string): string {
  const words = slug.replace(/[-_]+/g, ' ').trim();
  return words ? words.charAt(0).toUpperCase() + words.slice(1) : slug;
}

/** What changed: "Team change" for a team change record, else the changed object's kind. */
export function changeKindLabel(entry: ChangeRecordEntry): string {
  return entry.kind === 'team-change' ? 'Team change' : slugLabel(entry.change?.objectKind ?? 'change');
}

/** Who changed it: the actor kind, with the team member's id for a team member. */
export function changeActorText(entry: ChangeRecordEntry): string {
  const kind = slugLabel(entry.actorKind);
  return entry.actorKind === 'team-member' ? `${kind} · ${entry.actor.replace(/^team-member:/, '')}` : kind;
}

/** "2026-12-13 20:07 UTC". */
export function changeTime(entry: ChangeRecordEntry): string {
  const at = new Date(entry.atUtc);
  return Number.isNaN(at.getTime()) ? entry.atUtc : at.toISOString().slice(0, 16).replace('T', ' ') + ' UTC';
}
