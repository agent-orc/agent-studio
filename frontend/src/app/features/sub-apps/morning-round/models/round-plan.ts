import type { RoundMemberBudget } from '../../../../models/morning-round-settings.model';

export type RoundScope = 'changed' | 'all';

/** Older plans used the same estimate for every writer. */
type PlannedMember = RoundMemberBudget & { readonly estimatedTokens?: number };

/** The answer of `POST /api/projects/{p}/morning-round/runs/plan`. */
export interface RoundPlan {
  readonly instanceIds: readonly string[];
  readonly estimatedTokens: number;
  readonly tokensLeft: number;
  readonly requiresConfirmation: boolean;
  readonly memberBudgets: readonly PlannedMember[];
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
  readonly total: number;
  readonly each: number | null;
  readonly balances: readonly Required<PlannedMember>[];
  /** Ids of the members that would write. */
  readonly instanceIds: readonly string[];
}

export function choiceOf(scope: RoundScope, plan: RoundPlan): RoundChoice {
  const count = plan.memberBudgets.length;
  const average = count ? plan.estimatedTokens / count : 0;
  const balances = plan.memberBudgets.map(row => ({ ...row, estimatedTokens: row.estimatedTokens ?? average }));
  const uniform = balances.every(row => row.estimatedTokens === average);
  return {
    scope, overLimit: plan.requiresConfirmation, instanceIds: plan.instanceIds, balances,
    total: plan.estimatedTokens, each: uniform ? average : null,
  };
}
