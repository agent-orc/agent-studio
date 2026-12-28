export type RoundScope = 'changed' | 'all';

/** The answer of `POST /api/projects/{p}/morning-round/runs/plan`. A refusal over the limit names no members. */
export interface RoundPlan {
  readonly instanceIds?: readonly string[];
  readonly estimatedTokens: number;
  readonly tokensLeft: number;
}

/** What the server made of a plan or a start. */
export type RoundOutcome<T> =
  | { readonly kind: 'done'; readonly value: T }
  /** The run needs more tokens than are left today. */
  | { readonly kind: 'over-limit'; readonly plan: RoundPlan }
  | { readonly kind: 'nothing' }
  | { readonly kind: 'active' }
  | { readonly kind: 'refused'; readonly message: string };

const FAILED = 'The server did not answer. Please try again.';

/** A refusal of the plan or the run route, from the body of its answer. */
export function refusalOf(body: unknown): RoundOutcome<never> {
  const { errorCode, error, estimatedTokens, tokensLeft } = (body ?? {}) as Record<string, unknown>;
  if (errorCode === 'over-limit' && typeof estimatedTokens === 'number' && typeof tokensLeft === 'number') {
    return { kind: 'over-limit', plan: { estimatedTokens, tokensLeft } };
  }
  if (errorCode === 'run-active') return { kind: 'active' };
  if (errorCode === 'nothing-to-run') return { kind: 'nothing' };
  return { kind: 'refused', message: typeof error === 'string' && error.trim() ? error.trim() : FAILED };
}

/** One choice of the menu "Run again". */
export interface RoundChoice {
  readonly scope: RoundScope;
  readonly overLimit: boolean;
  /** What it costs and what is left. */
  readonly cost: string;
  /** Ids of the members that would write. */
  readonly instanceIds: readonly string[];
}

/** Tokens in thousands; a started thousand counts, so that nothing costs "0k". */
function thousands(tokens: number): string {
  return `${tokens <= 0 ? 0 : Math.max(1, Math.round(tokens / 1000))}k`;
}

export function choiceOf(scope: RoundScope, plan: RoundPlan, tokenLimit: number | null): RoundChoice {
  const over = plan.estimatedTokens - plan.tokensLeft;
  return {
    scope, overLimit: over > 0, instanceIds: plan.instanceIds ?? [],
    cost: `${thousands(plan.estimatedTokens)} tokens. ` + (over > 0
      ? `That is ${thousands(over)} above today's limit. Your click allows it once.`
      : `${thousands(plan.tokensLeft)}${tokenLimit === null ? '' : ` of ${thousands(tokenLimit)}`} are left today.`),
  };
}
