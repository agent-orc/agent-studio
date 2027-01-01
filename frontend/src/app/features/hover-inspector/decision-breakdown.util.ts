import type { ObservedValueOf } from 'rxjs';
import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { DecisionRecordsService } from '../../services/decision-records.service';
import { formatTokens } from '../../services/format.util';
import { formatTokenCostUsd } from '../../domain/tokens/token-cost-tooltip.util';
import { formatInspectorDuration } from './inspector-format.util';

/** The record of `GET /api/decision-records/{id}`. */
export type InspectedDecision = NonNullable<ObservedValueOf<ReturnType<DecisionRecordsService['read']>>>;
/** The cost of `GET /api/decision-records/{id}/cost`. */
export type InspectedDecisionCost = NonNullable<ObservedValueOf<ReturnType<DecisionRecordsService['cost']>>>;

/** Key pattern of a decision record, such as `DEC-AGT-12` or `DEC-INST-3`. */
const DECISION_KEY_PATTERN = /\bDEC-[A-Z0-9]+-[0-9]+\b/g;

/** Distinct decision record keys named in a text, in order of first mention. */
export function decisionKeysIn(text: string | null | undefined): string[] {
  if (!text) return [];
  return [...new Set([...text.matchAll(DECISION_KEY_PATTERN)].map(match => match[0].toUpperCase()))];
}

/** What the decision popover shows; a field the record lacks is null or empty. */
export interface DecisionInspectorView {
  readonly id: string;
  readonly href: string;
  readonly question: string;
  readonly status: string;
  readonly statusTone: StatusTone;
  readonly chosen: string | null;
  readonly rejected: readonly string[];
  readonly reason: string | null;
  readonly decider: string | null;
  readonly mode: string | null;
  readonly secondOpinion: string | null;
  readonly models: string | null;
  readonly versions: readonly string[];
}

/** Cost and impact lines from the decision cost route. */
export interface DecisionCostView {
  readonly making: string | null;
  readonly impact: readonly string[];
}

const DECIDER_KINDS: Record<string, string> = {
  owner: 'Owner',
  'team-member': 'Team member',
  engine: 'Engine',
  operator: 'Operator',
};

function sentence(words: string): string {
  const text = words.replaceAll('-', ' ');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

function optionLabel(record: InspectedDecision, choice: string): string {
  return record.options.find(option => option.id === choice)?.label ?? choice;
}

function shortVersion(version: string): string {
  if (/^[0-9a-f]{40,64}$/.test(version)) return version.slice(0, 12);
  if (/^sha256:[0-9a-f]{64}$/.test(version)) return version.slice(0, 19);
  return version;
}

function status(record: InspectedDecision): { label: string; tone: StatusTone } {
  switch (record.status) {
    case 'open': return { label: 'Open', tone: 'warning' };
    case 'overridden': return { label: 'Overridden by the owner', tone: 'info' };
    default: return { label: 'Decided', tone: 'success' };
  }
}

/** The popover content of one decision record. */
export function decisionInspectorView(record: InspectedDecision): DecisionInspectorView {
  const team = record.timeline.filter(step => step.teamDecision);
  const secondSteps = team.filter(step => step.teamDecision!.role.split(':')[0] === 'second-opinion');
  const second = secondSteps.at(-1);
  const secondIdentity = second?.deciders?.[0]?.identity ?? second?.teamDecision?.memberId ?? null;
  const secondOnly = new Set(secondSteps.flatMap(step => (step.deciders ?? []).map(person => person.identity)));
  const decider = record.deciders.find(person => !secondOnly.has(person.identity)) ?? record.deciders[0] ?? null;
  const right = team.find(step => step.teamDecision!.role === 'start')?.teamDecision?.right ?? team.at(-1)?.teamDecision?.right;
  const noSecond = team.some(step => step.teamDecision!.role.split(':')[0] === 'no-second-opinion');
  const { label, tone } = status(record);
  const models = [...new Set(record.deciders
    .filter(person => person.model)
    .map(person => [person.model, person.thinkingLevel].filter(Boolean).join(' · ')))];
  return {
    id: record.id,
    href: '#/decisions/' + encodeURIComponent(record.id),
    question: record.question,
    status: label,
    statusTone: tone,
    chosen: record.choice ? optionLabel(record, record.choice) : null,
    rejected: record.choice && record.options.length > 1
      ? record.options.filter(option => option.id !== record.choice).map(option => option.label)
      : [],
    reason: record.reasons?.trim() || null,
    decider: decider
      ? `${decider.identity} (${DECIDER_KINDS[decider.kind] ?? decider.kind}${decider.shadow ? ', shadow' : ''})`
      : null,
    mode: right ? sentence(right) : decider ? `${DECIDER_KINDS[decider.kind] ?? decider.kind} decision` : null,
    secondOpinion: second
      ? [secondIdentity, second.choice ? optionLabel(record, second.choice) : null, second.reasons?.trim() || null]
        .filter(Boolean).join(' · ') || null
      : noSecond ? 'None in the team' : null,
    models: models.length ? models.join(', ') : null,
    versions: (record.versions ?? []).map(entry => `${sentence(entry.kind)} ${entry.id} @ ${shortVersion(entry.version)}`),
  };
}

function usageLine(usage: InspectedDecisionCost['making']['total']): string | null {
  if (usage.calls <= 0 && usage.tokens <= 0) return null;
  const parts = [`${formatTokens(usage.tokens)} tok`];
  if (usage.listUsd != null) parts.push(formatTokenCostUsd(usage.listUsd) + (usage.unpricedTokens > 0 ? '+' : ''));
  parts.push(`${usage.calls} call${usage.calls === 1 ? '' : 's'}`);
  return parts.join(' · ');
}

/** Cost of making the decision and its measured impact. */
export function decisionCostView(cost: InspectedDecisionCost): DecisionCostView {
  const making = usageLine(cost.making.total);
  const deciders = cost.making.byDecider
    .filter(group => group.totals.tokens > 0)
    .map(group => `${group.label || group.key} ${formatTokens(group.totals.tokens)}`);
  const impact: string[] = [];
  if (cost.waiting.affectedCards > 0) {
    const held = cost.waiting.cards.filter(card => card.held).length;
    impact.push(`Held ${cost.waiting.affectedCards} card${cost.waiting.affectedCards === 1 ? '' : 's'} for `
      + `${formatInspectorDuration(cost.waiting.totalMilliseconds)}${held ? `, ${held} still waiting` : ''}`);
  }
  const follow = usageLine(cost.consequences.total);
  if (follow && cost.consequences.items.length) {
    impact.push(`${cost.consequences.items.length} follow-up run${cost.consequences.items.length === 1 ? '' : 's'}: ${follow}`);
  }
  const reviewed = (cost.aftermath ?? []).filter(item => item.reviewOutcome);
  if (reviewed.length) {
    impact.push(`Review after: ${reviewed.map(item => `${item.card} ${item.reviewOutcome}`).join(', ')}`);
  }
  const bugs = [...new Set((cost.aftermath ?? []).flatMap(item => item.linkedBugs))];
  if (bugs.length) impact.push(`Linked bugs: ${bugs.join(', ')}`);
  return {
    making: making ? making + (deciders.length > 1 ? ` (${deciders.join(', ')})` : '') : null,
    impact,
  };
}
