import type { StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { instructionSourceLabel, isUntrustedSource, type OperatorApproval } from '../../access';
import { evidenceHref, evidenceValue, type DecisionDelivery, type DecisionDetail } from '../../operator-attention';
import { PRESENTATION_PROPOSAL, presentationChanges } from '../../member-presentation';
import { countText, type DecideItem } from './decide-item';

/** How an answer is sent. `elsewhere` cannot be answered on the phone. */
export type DecideKind = 'card' | 'dossier' | 'delivery' | 'stuck' | 'approval' | 'hire' | 'revert' | 'member' | 'experiment' | 'elsewhere';

export interface DecideOption {
  readonly id: string;
  readonly label: string;
  readonly text?: string | null;
  readonly recommended?: boolean;
  readonly disabled?: boolean;
  /** The option needs an instruction in the person's own words. */
  readonly asksInstruction?: boolean;
}

interface DecideFact { readonly label: string; readonly value: string }
export interface DecideFile { readonly name: string; readonly href: string }
export interface DecideCheck { readonly tone: StatusTone; readonly label: string }

/** One question as the phone shows it, with what its answer needs. */
export interface DecideQuestion {
  readonly item: DecideItem;
  readonly kind: DecideKind;
  readonly title: string;
  readonly text: string;
  readonly options: readonly DecideOption[];
  readonly multiple?: boolean;
  /** One sentence why the main answer, or every answer, is not possible here. */
  readonly blocked?: string;
  readonly changeable?: boolean;
  /** The server stores an answer in the person's own words; no option counts as chosen then. */
  readonly ownAnswer?: boolean;
  /** The answer replaces one the server already has, so the list does not have the question any more. */
  readonly again?: boolean;
  /** The page that settles a question the phone cannot answer; without it the full Studio opens. */
  readonly page?: DecideFile;
  readonly facts: readonly DecideFact[];
  /** The exact request an approval allows. */
  readonly request?: string;
  /** Whether the step of an approval can be undone, as a complete text. */
  readonly undo?: string;
  /** The reason of the agent, shown apart as its own words. */
  readonly agentWords?: { readonly agent: string; readonly reason: string; readonly warning: string | null };
  /** What the person cannot see of the request; shown at the answer button. */
  readonly notice?: string;
  readonly checks: readonly DecideCheck[];
  readonly pictures: readonly DecideFile[];
  readonly files: readonly DecideFile[];
  /** Number of result files, also when the server lists only the first ones. */
  readonly fileCount: number;
  readonly detail?: DecisionDetail;
}

export interface DecideReply {
  readonly optionIds: readonly string[];
  /** An instruction, or the answer in the person's own words. */
  readonly instruction: string;
  readonly ownAnswer?: boolean;
  /** What the person adds to a chosen option: why, or what must be different. */
  readonly comment?: string;
}

/** The parts of `GET /api/decision-records/{id}` a team question needs. */
export interface DecideRecord {
  readonly status: string;
  readonly timeline: readonly {
    readonly teamHireApproval?: { candidate: string; estimatedWeeklyUsd: number; currentWeeklyUsd: number; weeklyBudgetUsd: number | null } | null;
    readonly revertProposal?: { action: string; addresseeKind: string } | null;
    readonly chatProposal?: { kind: string; args: unknown } | null;
    readonly reasons?: string | null;
  }[];
}

/** The parts of `GET /api/workspaces/{id}/team-members/items/{itemId}` the question of a member needs. */
export interface DecideMemberItem {
  readonly state: string;
  readonly title: string;
  readonly body: string;
  readonly options?: readonly string[] | null;
  /** What each option leads to, in the order of the options. */
  readonly optionNotes?: readonly string[] | null;
  readonly recommendedOption?: string | null;
  readonly deadlineUtc?: string | null;
  readonly decisionOutcome?: { readonly chosenOption?: string | null } | null;
}

const EMPTY = { facts: [], checks: [], pictures: [], files: [], fileCount: 0, options: [] } as const;
const NOT_ALLOWED = 'You do not have the right to answer this.';
const PICTURE = /\.(png|jpe?g|webp|gif|svg)$/i;
export const OWN_INSTRUCTION = 'own-instruction';

/** The longest comment the server takes with an answer of this kind. */
export function commentLimit(question: DecideQuestion): number {
  return question.kind === 'dossier' ? 20_000 : question.kind === 'approval' ? 500 : question.kind === 'revert' ? 1600 : 4000;
}

/** What stops "Accept", by readiness class of the server. */
const MISSING: Readonly<Record<string, string>> = {
  ready: NOT_ALLOWED,
  'review-concerns': 'The review still has open points.',
  'integrated-unverified': 'The tests of the combined version have not passed yet.',
  'not-integrated': 'The work is not part of the shared version yet.',
  'verdict-stale': 'The work changed after its review.',
  'no-content-verdict': 'The review is not finished yet.',
  'waiting-deploy': 'The new version is not running yet.',
  'owner-decision': 'Another decision must come first.',
  blocked: 'Another problem must be solved first.',
};

function facts(...rows: readonly (readonly [string, string | null | undefined])[]): DecideFact[] {
  return rows.flatMap(([label, value]) => value?.trim() ? [{ label, value: value.trim() }] : []);
}

/** "results/restore-report.html" reads "Restore report". */
function fileName(path: string): string {
  const name = path.split('/').at(-1)!.replace(/\.[^.]+$/, '').replace(/[-_.]+/g, ' ').trim();
  return name ? name[0].toUpperCase() + name.slice(1) : path;
}

function reviewChecks(delivery: DecisionDelivery): DecideCheck[] {
  const review = evidenceValue(delivery.currentReview);
  if (!review) return [{ tone: 'neutral', label: 'No review yet' }];
  const concern = delivery.readiness?.readiness === 'review-concerns'
    || review.aspects.some(aspect => /^(block|blocked|fail|failed)$/i.test(aspect.status));
  const tests: DecideCheck = review.buildTestsResult === 'passed' ? { tone: 'success', label: 'Tests passed' }
    : review.buildTestsResult === 'failed' || review.buildTestsResult === 'integration-red' ? { tone: 'danger', label: 'Tests failed' }
    : { tone: 'neutral', label: 'No test result' };
  return [concern ? { tone: 'warning', label: 'Review has open points' } : { tone: 'success', label: 'Review passed' }, tests];
}

/** The acceptance the server permits. Against open evidence it needs a reason, which the Owner's group states. */
export function deliveryAcceptance(item: DecideItem, detail: DecisionDetail): 'accept' | 'accept-with-reason' | null {
  const permits = (id: string) => detail.permittedActions.some(action => action.id === id);
  if (permits('accept')) return 'accept';
  return item.ownerReason?.selectable && permits('accept-with-reason') ? 'accept-with-reason' : null;
}

function deliveryQuestion(detail: DecisionDetail, base: DecideQuestion): DecideQuestion {
  const allowed = new Set(detail.permittedActions.map(action => action.id));
  const owner = base.item.ownerReason;
  // AGT-5490: an open question of the card comes first, and only the card can answer it.
  if (owner && !owner.selectable) return { ...base, title: detail.title,
    page: { name: 'Open card', href: '#/tasks/' + encodeURIComponent(base.item.cardKey ?? base.item.subjectKey) } };
  const accept = deliveryAcceptance(base.item, detail) !== null;
  const advice = evidenceValue(detail.recommendation);
  const option = (id: string, label: string, effect: string, asksInstruction = false): DecideOption => {
    const recommended = advice?.optionId === id;
    return { id, label, asksInstruction, recommended, disabled: id === 'accept' ? !accept : !allowed.has(id),
      text: (recommended ? evidenceValue(advice.reason) : null) || effect };
  };
  return {
    ...base, kind: 'delivery', title: detail.title,
    options: [option('accept', 'Accept', 'The work is done.'), option('send-back', 'Send back', 'A new round starts with your instruction.', true)],
    blocked: accept ? undefined
      : MISSING[detail.delivery?.readiness?.readiness ?? ''] ?? 'This work cannot be accepted at the moment.',
  };
}

function stuckQuestion(detail: DecisionDetail, base: DecideQuestion): DecideQuestion {
  // Without prepared choices the only answer is an instruction for the next round.
  return base.options.length === 0 ? { ...base, kind: 'stuck' } : {
    ...base, kind: 'stuck',
    options: [...base.options, { id: OWN_INSTRUCTION, label: 'Something else', text: 'Say it in your own words.', asksInstruction: true }],
  };
}

/** The question of one attention item, from its brief detail. */
export function detailQuestion(item: DecideItem, detail: DecisionDetail & { shortText?: string }): DecideQuestion {
  const advice = evidenceValue(detail.recommendation);
  const waits = evidenceValue(detail.whatWaits) ?? [];
  const delivery = detail.delivery;
  const brief = delivery?.brief.current ?? delivery?.brief.original;
  const results = delivery ? evidenceValue(delivery.results) ?? [] : [];
  const files = results.map(file => ({ name: fileName(file.path), href: file.link.href }));
  const title = detail.question?.trim() || item.title;
  const text = detail.shortText?.trim() || item.shortText;
  const actions = new Set(detail.permittedActions.map(action => action.id));
  const base: DecideQuestion = {
    ...EMPTY, item, kind: 'elsewhere', title, text: text === title ? '' : text, detail,
    options: detail.options.map(option => {
      const recommended = advice?.optionId === option.id;
      return { id: option.id, label: option.label, recommended,
        text: option.consequences || (recommended ? evidenceValue(advice.reason) : null) };
    }).sort((a, b) => Number(b.recommended) - Number(a.recommended)),
    facts: facts(['Card', item.cardKey], ['Title', title === detail.title ? null : detail.title], ['Project', item.projectName],
      ['Asked by', evidenceValue(detail.requester)], ['Why now', detail.whyNow],
      ['Why this is recommended', evidenceValue(advice?.reason)],
      ['Goal', brief?.goal.sentence], ['Expected result', brief?.expectedOutput.sentence], ['Done when', brief?.acceptance.sentence],
      ['Cards that wait', waits.map(card => card.key).filter(key => key !== item.cardKey).join(', ')],
      ['Without an answer', evidenceValue(detail.noAnswerOutcome)]),
    checks: delivery ? reviewChecks(delivery) : [],
    pictures: results.filter(file => PICTURE.test(file.path)).slice(0, 4)
      .map(file => ({ name: fileName(file.path), href: file.link.href })),
    files, fileCount: delivery?.totals?.results ?? files.length,
  };
  if (item.group === 'accept' && delivery) return deliveryQuestion(detail, base);
  if (item.group === 'stuck' && delivery) return stuckQuestion(detail, base);
  if (item.subjectKind === 'sub-app' && actions.has('review-sub-app')) return { ...base, kind: 'experiment' };
  if (actions.has('decide') && detail.cardRevision) return { ...base, kind: 'card', changeable: true, ownAnswer: !!detail.acceptsOwnAnswer };
  if (actions.has('decide-in-dossier') && detail.decisionId && detail.decisionKind)
    return { ...base, kind: 'dossier', changeable: true, ownAnswer: !!detail.acceptsOwnAnswer, multiple: detail.decisionKind === 'multi' };
  if (item.occurrenceId.startsWith('provider.sign-in-required|')) {
    const [host] = detail.evidence;
    const href = host && evidenceHref(host);
    return { ...base, blocked: 'Sign in on the machine itself. This entry closes when the sign-in works again.',
      page: href ? { name: host.label, href } : undefined };
  }
  const answerable = detail.requiredDecider || detail.decisionId;
  return { ...base, blocked: answerable ? NOT_ALLOWED : 'This question needs the full Studio.' };
}

/** An operator asks for one exact request; the plain texts come first and the person can open all of the request. */
export function approvalQuestion(question: DecideQuestion, approval: OperatorApproval | null): DecideQuestion {
  if (!approval) return { ...question, kind: 'elsewhere', blocked: NOT_ALLOWED, options: [] };
  const { sentence, effect, undo, contentNotice } = approval.explanation;
  const agent = approval.principalName ?? 'An agent';
  return {
    ...question, kind: 'approval', blocked: undefined, title: sentence, text: effect, undo, notice: contentNotice ?? undefined,
    agentWords: { agent, reason: approval.reason ?? 'Not stated',
      warning: isUntrustedSource(approval.instructionSource)
        ? `Instruction source: ${instructionSourceLabel(approval.instructionSource)}. The agent read this somewhere, so check it with care.` : null },
    options: [
      { id: 'approve', label: 'Approve', text: 'The step runs once.' },
      { id: 'reject', label: 'Reject', text: 'The step does not run.' },
    ],
    facts: facts(['Step', approval.operationTitle], ['Asked by', agent], ['Applies to', approval.target ?? 'The whole workspace'],
      ['Instruction source', instructionSourceLabel(approval.instructionSource)]),
    request: `${approval.method} ${approval.path}${approval.query}` + (approval.parameters ? `\n\n${approval.parameters}` : ''),
  };
}

/** A team question from its decision record, or null when the record is decided. */
export function recordQuestion(item: DecideItem, record: DecideRecord): DecideQuestion | null {
  if (record.status !== 'open') return null;
  const base: DecideQuestion = { ...EMPTY, item, kind: 'elsewhere', title: item.title, text: item.shortText === item.title ? '' : item.shortText,
    blocked: 'This question needs the full Studio.' };
  const first = record.timeline[0];
  if (first?.teamHireApproval) {
    const hire = first.teamHireApproval;
    const usd = (value: number) => `$${value.toLocaleString('en-US', { maximumFractionDigits: 2 })} a week`;
    return { ...base, kind: 'hire', blocked: undefined,
      options: [{ id: 'approve', label: 'Approve hire', text: `${hire.candidate} costs about ${usd(hire.estimatedWeeklyUsd)}.` }],
      facts: facts(['New member', hire.candidate], ['Cost', usd(hire.estimatedWeeklyUsd)], ['Team cost now', usd(hire.currentWeeklyUsd)],
        ['Team budget', hire.weeklyBudgetUsd === null ? null : usd(hire.weeklyBudgetUsd)]) };
  }
  if (first?.revertProposal) {
    const restore = first.revertProposal.action === 'restore-version';
    return { ...base, kind: 'revert',
      blocked: restore ? 'To go back, open the earlier version in the full Studio first.' : undefined,
      options: [
        { id: 'revert', label: 'Undo the change', text: 'The earlier version comes back.', disabled: restore },
        { id: 'keep', label: 'Keep the change', text: 'Nothing changes.' },
      ],
      facts: facts(['Project', item.projectName]) };
  }
  if (first?.chatProposal?.kind === PRESENTATION_PROPOSAL)
    return { ...base, blocked: 'Approve or reject this on the page of the decision.',
      page: { name: 'Open decision', href: '#/decisions/' + encodeURIComponent(item.subjectKey) },
      facts: facts(...presentationChanges(first.chatProposal.args).map(change =>
        [change.label, `${change.before ?? 'Not set'} → ${change.after ?? 'Not set'}`] as const), ['Reason', first.reasons]) };
  return base;
}

/** The question of a team member from its item, or null when it is answered or expired. */
export function memberQuestion(item: DecideItem, request: DecideMemberItem): DecideQuestion | null {
  if (!['open', 'draft', 'deferred'].includes(request.state)) return null;
  const options = (request.options ?? []).map((label, index) => ({
    // The text of an option is no identifier for the page.
    id: `option-${index + 1}`, label, recommended: label === request.recommendedOption, text: request.optionNotes?.[index] ?? null,
  })).sort((a, b) => Number(b.recommended) - Number(a.recommended));
  const deadline = request.deadlineUtc ? new Date(request.deadlineUtc) : null;
  return {
    ...EMPTY, item, kind: options.length ? 'member' : 'elsewhere', title: request.title, text: request.body, options,
    blocked: options.length ? undefined : 'This question needs the full Studio.',
    facts: facts(['Asked by', item.member?.name], ['Role', item.member?.role], ['Project', item.projectName],
      ['Answer until', deadline?.toLocaleString('en-GB', { dateStyle: 'medium', timeStyle: 'short' })]),
  };
}

/** "3 reports", or "12 files" when other files are among them. */
export function proofText(question: DecideQuestion): string {
  const reports = question.fileCount === question.files.length && question.detail?.delivery
    && (evidenceValue(question.detail.delivery.results) ?? []).every(file => /\.(html?|pdf|md)$/i.test(file.path));
  return reports ? countText(question.fileCount, 'report', 'reports') : countText(question.fileCount, 'file', 'files');
}
