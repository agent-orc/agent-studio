import type { ChatParticipant, ConversationEvent, ConversationOpinion, OpinionVerdict, RawLineRange } from 'coding-agent-chat/core';
import { teamHref } from '../../core/navigation/studio-route';
import type { RegistryWorkspaceListItem } from '../../models/task.model';
import { memberParticipant } from './chat-recipient';
import type { ChatOpinionAnswer, ChatOpinionGroup, ChatVerdict, OrchestratorChatTurn } from './models/orchestrator.model';

/** Stands for a member whose opinion names nobody. */
export const UNKNOWN_MEMBER = 'Team member';
const OWNER: ChatParticipant = { id: 'owner', name: 'Owner', kind: 'person', avatar: { initials: 'O', colorIndex: 1 } };
const STANCE: Record<ChatVerdict['stance'], string> = { yes: 'Yes', no: 'No', conditional: 'Conditional' };

/** Address of the project's team editor, or the Team page while the registry does not list the project. */
export function teamEditorHref(workspaces: readonly RegistryWorkspaceListItem[], project: string | null): string {
  for (const workspace of workspaces) {
    const match = workspace.projects.find(item => item.displayName === project || item.id === project);
    if (match) return teamHref({ kind: 'team', teamMemberId: `editor:${match.id}`, workspaceId: workspace.id });
  }
  return teamHref({ kind: 'team', teamMemberId: null });
}

/** The exchanges the transcript can place: each has its first answer among the turns. */
export function placedOpinionGroups(
  turns: readonly OrchestratorChatTurn[], groups: readonly ChatOpinionGroup[],
): ChatOpinionGroup[] {
  const ids = new Set(turns.map(turn => turn.id));
  return groups.filter(group => ids.has(group.answerTurnId));
}

/** An independent answer reads inside its group. Without the group it stays a message of its own. */
export function showsInOpinionGroup(turn: OrchestratorChatTurn, groups: readonly ChatOpinionGroup[]): boolean {
  const link = turn.opinion;
  return !!link && link.role !== 'notice' && groups.some(group => group.decisionId === link.decisionId);
}

/**
 * AGT-5103: the library `opinion.group` of an exchange. On a chat answer it takes the place of the
 * first answer's message, so it keeps that event id; `answerBody` is the message text it replaces.
 */
export function opinionGroupEvent(
  group: ChatOpinionGroup, answer: OrchestratorChatTurn, answerBody: string, rawRange: RawLineRange,
): ConversationEvent {
  const replaces = group.kind === 'answer';
  return {
    id: replaces ? answer.id : `opinion:${group.decisionId}`,
    kind: 'opinion.group',
    timestamp: answer.ts,
    rawRange,
    question: group.question,
    opinions: group.opinions.map((opinion, index) => ({
      author: author(opinion),
      text: index > 0 ? opinion.text : replaces ? answerBody : 'Proposed this action in the answer above.',
      status: opinion.status,
      blind: opinion.blind,
      verdict: opinion.verdict ? libraryVerdict(opinion.verdict) : null,
    } satisfies ConversationOpinion)),
    outcome: group.outcome,
    decision: decision(group),
  };
}

/** "Overridden" only when the owner replaced an outcome; an open split is decided, not overridden. */
export function ownerDecisionLabel(overridden: NonNullable<ChatOpinionGroup['overridden']>): string {
  return `${overridden.replaces ? 'Overridden' : 'Decided'} by the owner${overridden.lessonRecorded ? ' · lesson recorded' : ''}`;
}

export function opinionChoiceLabel(group: ChatOpinionGroup, choice: string): string {
  return group.options.find(option => option.id === choice)?.label ?? choice;
}

function decision(group: ChatOpinionGroup) {
  const decider = group.decision;
  const overridden = group.overridden;
  if (!decider && !overridden) return null;
  const verdict = decider?.verdict;
  const parts = [
    decider ? decider.text || (decider.status === 'running' ? 'Deciding this dispute.' : 'No verdict was given.') : '',
    verdict ? `**Verdict: ${STANCE[verdict.stance] ?? verdict.stance} · ${verdict.position}**` : '',
    overridden ? `**${ownerDecisionLabel(overridden)}:** ${opinionChoiceLabel(group, overridden.choice)}` : '',
    overridden?.reason ? overridden.reason.split('\n').map(line => `> ${line}`).join('\n') : '',
  ];
  return { author: decider ? author(decider) : OWNER, text: parts.filter(Boolean).join('\n\n') };
}

function author(answer: ChatOpinionAnswer): ChatParticipant {
  return answer.member ? memberParticipant(answer.member) : { id: answer.role, name: UNKNOWN_MEMBER, kind: 'agent' };
}

function libraryVerdict(verdict: ChatVerdict): OpinionVerdict {
  return { position: verdict.position, stance: verdict.stance, ...(verdict.optionId ? { optionId: verdict.optionId } : {}) };
}
