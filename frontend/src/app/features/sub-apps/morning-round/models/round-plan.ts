import type { RoundMemberBudget } from '../../../../models/morning-round-settings.model';

export type RoundScope = 'changed' | 'all';

/** The answer of `POST /api/projects/{p}/morning-round/runs/plan`. */
export interface RoundPlan {
  readonly instanceIds: readonly string[];
  readonly estimatedTokens: number;
  readonly tokensLeft: number;
  readonly requiresConfirmation: boolean;
  readonly memberBudgets: readonly RoundMemberBudget[];
}

/** What the server made of a plan or a start. */
export type RoundOutcome<T> =
  | { readonly kind: 'done'; readonly value: T }
  /** A member has too few weekly tokens. */
  | { readonly kind: 'over-limit'; readonly plan: RoundPlan }
  | { readonly kind: 'nothing' }
  | { readonly kind: 'active' }
  | { readonly kind: 'refused'; readonly message: string };

const FAILED = 'The server did not answer. Please try again.';

/** A refusal of the plan or the run route, from the body of its answer. */
export function refusalOf(body: unknown): RoundOutcome<never> {
  const { errorCode, error, estimatedTokens, tokensLeft, memberBudgets, instanceIds } = (body ?? {}) as Record<string, unknown>;
  if (errorCode === 'over-limit' && typeof estimatedTokens === 'number' && typeof tokensLeft === 'number'
      && Array.isArray(memberBudgets) && Array.isArray(instanceIds)) {
    return { kind: 'over-limit', plan: { estimatedTokens, tokensLeft, memberBudgets, instanceIds, requiresConfirmation: true } };
  }
  if (errorCode === 'run-active') return { kind: 'active' };
  if (errorCode === 'nothing-to-run') return { kind: 'nothing' };
  return { kind: 'refused', message: typeof error === 'string' && error.trim() ? error.trim() : FAILED };
}

/** One choice of the menu "Run again". */
export interface RoundChoice {
  readonly scope: RoundScope;
  readonly overLimit: boolean;
  /** Expected tokens per writer, including a possible objection. */
  readonly estimate: number;
  readonly balances: readonly RoundMemberBudget[];
  /** Ids of the members that would write. */
  readonly instanceIds: readonly string[];
}

export function choiceOf(scope: RoundScope, plan: RoundPlan): RoundChoice {
  const count = plan.memberBudgets.length;
  return {
    scope, overLimit: plan.requiresConfirmation, instanceIds: plan.instanceIds, balances: plan.memberBudgets,
    estimate: count ? plan.estimatedTokens / count : 0,
  };
}
