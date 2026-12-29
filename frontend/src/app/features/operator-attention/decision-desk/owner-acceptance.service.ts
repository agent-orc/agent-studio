import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import type { OperatorAttentionItem } from '../models/operator-attention.model';
import { DecisionActionService, decisionError, staleDecision } from './decision-action.service';
import { decisionDetailQuery, type DecisionDetail } from './decision-detail';

const DETAIL_PATH = '/api/operator/attention/detail';
const GONE = 'This card does not wait any more.';

export type OwnerCardDetail = DecisionDetail & { shortText?: string | null };

/** A card as the confirmation shows it, or why no acceptance can be sent: it is gone, not permitted, or could not be read. */
export type OwnerCandidate = OwnerReadyCard | { readonly outcome: 'skipped' | 'failed' | 'not-run'; readonly cause: string };

export interface OwnerReadyCard {
  readonly detail: OwnerCardDetail;
  readonly action: 'accept' | 'accept-with-reason';
  readonly key: string;
}

export type OwnerAnswer =
  | { readonly kind: 'applied' }
  /** The server wants a second factor given for exactly this card's request; nothing was applied. */
  | { readonly kind: 'step-up'; readonly target: StepUpTarget }
  | { readonly kind: 'skipped' | 'failed'; readonly cause: string };

/**
 * AGT-5490: reads and accepts one card of the group "Finished, only you can
 * accept" through the calls of the single acceptance. The server checks the
 * permission, the evidence and the second factor of every card again.
 */
@Injectable({ providedIn: 'root' })
export class OwnerAcceptanceService {
  private readonly http = inject(HttpClient);
  private readonly actions = inject(DecisionActionService);

  read(item: OperatorAttentionItem): Promise<OwnerCardDetail> {
    return firstValueFrom(this.http.post<OwnerCardDetail>(DETAIL_PATH, { ...decisionDetailQuery(item), view: 'brief' }));
  }

  /** The card at the revision the person confirms, with the acceptance the server permits. */
  async prepare(item: OperatorAttentionItem): Promise<OwnerCandidate> {
    try {
      const detail = await this.read(item);
      if (detail.dueState === 'decided') return { outcome: 'skipped', cause: GONE };
      const permitted = new Set(detail.permittedActions.map(action => action.id));
      const action = permitted.has('accept') ? 'accept' : permitted.has('accept-with-reason') ? 'accept-with-reason' : null;
      if (action && detail.project && detail.delivery) return { detail, action, key: operationKey() };
      return { outcome: 'failed',
        cause: detail.delivery?.stop?.reason || detail.delivery?.readiness?.reason || 'The server does not permit this acceptance.' };
    } catch (error: unknown) {
      if (error instanceof HttpErrorResponse && error.status === 404) return { outcome: 'skipped', cause: GONE };
      return { outcome: 'not-run', cause: decisionError(error, 'The card could not be read. Close this and try again.') };
    }
  }

  async accept(card: OwnerReadyCard, reason: string, attempt = 0): Promise<OwnerAnswer> {
    const { detail, action, key } = card;
    try {
      const receipt = await firstValueFrom(this.actions.submit(detail, action,
        { occurrenceId: detail.occurrenceId, revision: detail.revision, idempotencyKey: key, reason }));
      if (receipt?.status === 'applied') return { kind: 'applied' };
      if (receipt?.status === 'pending-approval') return { kind: 'skipped', cause: 'This acceptance waits for an approval.' };
      return this.refusal(card, receipt?.failure ?? receipt);
    } catch (error: unknown) {
      // A lost response is sent once more with the same key; the server returns the recorded receipt.
      if (error instanceof HttpErrorResponse && (error.status === 0 || error.status >= 502) && attempt === 0)
        return this.accept(card, reason, 1);
      return this.refusal(card, error);
    }
  }

  private refusal({ detail }: OwnerReadyCard, error: unknown): OwnerAnswer {
    // The key stays: the confirmation admits only the unchanged request. Phone and round name the same action.
    const target = refusedStepUp(error, STEP_UP_ACTIONS.teamMemberChange, `You confirm: accept card ${detail.subjectKey}.`);
    if (target) return { kind: 'step-up', target };
    if (staleDecision(error)) return { kind: 'skipped', cause: 'The card changed after this confirmation opened. Nothing was applied.' };
    return { kind: 'failed', cause: decisionError(error, 'The server did not confirm this acceptance.') };
  }
}

function operationKey(): string {
  // `randomUUID` exists only on a secure origin.
  return globalThis.crypto?.randomUUID?.() ?? `desk-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}
