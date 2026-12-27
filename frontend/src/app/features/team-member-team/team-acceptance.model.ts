import { taskModeLabel } from '../../services/format.util';
import type { TaskMode } from '../../models/task.model';
import { holdsRight, type TeamDefinition, type TeamEditorMember, type TeamRelation, type TeamRight } from './team-editor.model';

export const CARD_ACCEPTANCE = 'card.acceptance';

export const ACCEPTANCE_MODES = [
  { mode: 'shadow', label: 'Advise only' },
  { mode: 'act', label: 'Accept or send back when both agree' },
] as const;
type AcceptanceMode = typeof ACCEPTANCE_MODES[number]['mode'];

/** The fields of a `card.acceptance` right the Owner sets; an absent key stays unchanged. */
export interface AcceptanceChange { mode?: AcceptanceMode; ownerKeptCardKinds?: string[] }

const MODES: readonly TaskMode[] = ['coding', 'planning', 'research', 'concept'];

/**
 * What a card of any project can be: a decision, an execution mode or a card type. No project
 * setting narrows the list, so the Owner can also keep a kind before its first card exists.
 */
export const CARD_KINDS: readonly { value: string; label: string }[] = [
  ...MODES.map(mode => ({ value: mode, label: taskModeLabel(mode) })),
  { value: 'decision', label: 'Decision' },
  { value: 'bug', label: 'Bug' },
  { value: 'feature', label: 'Feature' },
  { value: 'chore', label: 'Chore' },
];

/** The server compares card kinds without regard to case. */
export function sameCardKind(left: string, right: string): boolean {
  return left.toLowerCase() === right.toLowerCase();
}

function cardKindLabel(kind: string): string {
  return CARD_KINDS.find(option => sameCardKind(option.value, kind))?.label ?? kind;
}

/** The right with the change applied; an empty list of kept kinds leaves the team file. */
export function withAcceptance(right: TeamRight, change: AcceptanceChange): TeamRight {
  const next: TeamRight = { ...right, ...change };
  if (!next.ownerKeptCardKinds?.length) delete next.ownerKeptCardKinds;
  return next;
}

/** The server asks the first member with this relation. */
export function secondOpinionGiver(relations: readonly TeamRelation[], memberId: string): string | undefined {
  return relations.find(relation => relation.kind === 'second-opinion-for' && relation.to === memberId)?.from;
}

/** One sentence for each member the draft newly allows to accept or send back cards. */
export function acceptanceAuthorityChanges(before: TeamDefinition | undefined, after: TeamDefinition | null,
  members: ReadonlyMap<string, TeamEditorMember>): string[] {
  const acts = (right: TeamRight) =>
    right.decisionKind === CARD_ACCEPTANCE && right.right === 'with-second-opinion' && right.mode === 'act';
  return (after?.rights ?? []).filter(acts).flatMap(right => {
    const member = [...members.values()].find(candidate => holdsRight(candidate, right));
    if (before?.rights.some(prior => acts(prior) && (member ? holdsRight(member, prior) : prior.holder === right.holder))) return [];
    const giver = member && secondOpinionGiver(after?.relations ?? [], member.id);
    const name = member?.name ?? right.holder;
    const kept = right.ownerKeptCardKinds ?? [];
    return [(giver
      ? `${name} and ${members.get(giver)?.name ?? giver} can accept held cards or send them back when both agree, without asking you.`
      : `${name} can accept held cards or send them back once another member gives the second opinion and both agree.`)
      + (kept.length ? ` You keep: ${kept.map(cardKindLabel).join(', ')}.` : '')];
  });
}
