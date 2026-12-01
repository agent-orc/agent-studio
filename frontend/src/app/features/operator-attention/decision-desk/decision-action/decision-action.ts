import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, TemplateRef,
  afterNextRender, computed, inject, input, linkedSignal, output, signal, viewChild,
} from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import type { PrepareWorkbenchDecisionRequest, WorkbenchDecisionResult } from '../../../../models/project-docs.model';
import { AuthSessionState } from '../../../../services/auth.service';
import { PublicDemoModeService } from '../../../../services/public-demo-mode.service';
import { TaskService } from '../../../../services/task.service';
import { WorkbenchDecisionStore } from '../../../project-detail/state/workbench-decision.store';
import { createOperationId } from '../../../project-detail/components/workbench-decision-panel/workbench-decision-panel.util';
import { deciderName } from '../../../../models/decision-card-presentation';
import {
  type DecisionDetail, type DecisionLink, decisionSubject, decisionTaskLink, deliveryActionLabels, evidenceValue,
} from '../decision-detail';
import {
  type DeliveryAction, type DeliveryCommand, DecisionActionService, decisionError,
  isDeliveryAction, staleDecision,
} from '../decision-action.service';
import { DecisionProofStepComponent } from '../decision-proof-step/decision-proof-step';
import { DecisionReceiptComponent } from '../decision-receipt/decision-receipt';

interface Draft {
  ids: string[];
  reason: string;
  instruction: string;
}

interface Preview {
  detail: DecisionDetail;
  draft: Draft;
  commandId: string;
  dossier?: { request: PrepareWorkbenchDecisionRequest; prepared: WorkbenchDecisionResult };
}

const EMPTY_DRAFT: Draft = { ids: [], reason: '', instruction: '' };
const STALE = 'The decision evidence changed. Refresh the detail and review a new preview.';

@Component({
  selector: 'app-decision-action',
  imports: [DecisionReceiptComponent, DecisionProofStepComponent],
  templateUrl: './decision-action.html',
  styleUrl: './decision-action.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionActionComponent {
  readonly detail = input.required<DecisionDetail>();
  readonly linkTemplate = input.required<TemplateRef<{ $implicit: DecisionLink; label?: string }>>();
  readonly finished = output<DecisionDetail | undefined>();
  readonly refreshRequested = output<void>();

  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly dossiers = inject(WorkbenchDecisionStore);
  private readonly actions = inject(DecisionActionService);
  private readonly auth = inject(AuthSessionState);
  private readonly readOnly = inject(PublicDemoModeService).readOnly;
  private readonly injector = inject(Injector);
  private readonly lifetime = inject(DestroyRef);
  private readonly heading = viewChild<ElementRef<HTMLElement>>('actionHeading');
  private readonly reviewButton = viewChild<ElementRef<HTMLButtonElement>>('reviewButton');
  private readonly previewHeading = viewChild<ElementRef<HTMLElement>>('previewHeading');

  readonly mode = computed(() => {
    const data = this.detail();
    if (!data.project || this.readOnly()) return null;
    const ids = data.permittedActions.map(action => action.id);
    if (data.delivery?.cardRevision && ids.some(isDeliveryAction)) return 'delivery';
    if (data.cardRevision && data.requiredDecider && ids.includes('decide') && decisionTaskLink(data.owner))
      return 'native';
    if (data.decisionId && data.decisionKind && (data.dossierFingerprint || data.dossierRevision)
      && ids.includes('decide-in-dossier')) return 'dossier';
    return null;
  });
  readonly options = computed(() => this.mode() === 'delivery'
    ? this.detail().permittedActions.filter(action => isDeliveryAction(action.id))
      .map(action => ({ id: action.id, label: deliveryActionLabels[action.id], consequences: null, effort: null, risk: null }))
    : this.detail().options);
  readonly recommendation = computed(() => evidenceValue(this.detail().recommendation));
  readonly decider = computed(() => deciderName(this.detail().requiredDecider));
  readonly multi = computed(() => this.mode() === 'dossier' && this.detail().decisionKind === 'multi');
  readonly currentReceipt = computed(() => this.actions.receipts().find(entry =>
    entry.receipt.intent.occurrenceId === this.detail().occurrenceId
    && entry.receipt.intent.project === this.detail().project));
  readonly pendingReceipt = computed(() => {
    const receipt = this.currentReceipt()?.receipt;
    return receipt?.status === 'pending-approval' && receipt.intent.sourceRevision === this.detail().revision ? receipt : null;
  });
  readonly proof = computed(() => this.detail().delivery?.stop?.uncoveredPublication);
  readonly proofRoute = computed(() => '/api/projects/' + encodeURIComponent(this.detail().project ?? '') + '/external-verifications');
  readonly staleMessage = STALE;
  readonly draft = linkedSignal<string, Draft>({ source: () => this.detail().revision, computation: () => EMPTY_DRAFT });
  readonly preview = signal<Preview | null>(null);
  readonly outdated = computed(() => !!this.preview() && this.preview()?.detail.revision !== this.detail().revision);
  readonly busy = signal(false);
  readonly error = linkedSignal<string, string | null>({ source: () => this.detail().revision, computation: () => null });
  readonly stale = linkedSignal({ source: () => this.detail().revision, computation: () => false });
  readonly sendBack = computed(() => this.mode() === 'delivery' && this.draft().ids.includes('send-back'));
  readonly reasonLength = computed(() => this.mode() === 'dossier' ? 20_000 : 4000);
  readonly canReview = computed(() => {
    const draft = this.draft();
    const options = this.options();
    const reason = draft.reason.trim();
    return !this.busy() && !this.stale() && draft.ids.length > 0
      && draft.ids.every(id => options.some(option => option.id === id))
      && reason.length >= (draft.ids.includes('accept-with-reason') && this.mode() === 'delivery' ? 8 : 1)
      && (!this.sendBack() || !!draft.instruction.trim());
  });

  label(id: string): string {
    return this.options().find(option => option.id === id)?.label ?? id;
  }

  choose(id: string, selected: boolean): void {
    const draft = this.draft();
    const ids = !this.multi() ? [id] : selected ? [...draft.ids, id] : draft.ids.filter(value => value !== id);
    const advice = this.recommendation();
    const reason = !draft.reason && advice?.optionId === id ? evidenceValue(advice.reason) ?? '' : draft.reason;
    this.draft.set({ ...draft, ids, reason: reason.slice(0, this.reasonLength()) });
  }

  setText(field: 'reason' | 'instruction', event: Event): void {
    this.draft.update(draft => ({ ...draft, [field]: (event.target as HTMLTextAreaElement).value }));
  }

  async review(): Promise<void> {
    if (!this.canReview()) return;
    const detail = this.detail();
    const preview: Preview = { detail, draft: this.draft(), commandId: createOperationId() };
    this.error.set(null);
    this.busy.set(true);
    try {
      if (this.mode() === 'dossier') {
        const request: PrepareWorkbenchDecisionRequest = {
          operationId: preview.commandId,
          outcome: 'record-only',
          expectedRevision: detail.dossierRevision ?? null,
          expectedFingerprint: detail.dossierFingerprint ?? null,
          actor: this.auth.status()?.user?.displayName ?? 'Operator',
          archiveReason: null, task: null,
          responses: [
            ...(detail.dossierResponses ?? []).filter(response => response.decisionId !== detail.decisionId),
            { decisionId: detail.decisionId!, kind: detail.decisionKind!, selectedOptionIds: preview.draft.ids,
              comment: preview.draft.reason.trim() },
          ],
        };
        const prepared = await firstValueFrom(this.dossiers.prepare(detail.project!, detail.subjectKey, request));
        if (!prepared.success) throw prepared;
        preview.dossier = { request, prepared };
      }
      if (this.detail().revision !== detail.revision) {
        this.requireFreshPreview();
        return;
      }
      this.preview.set(preview);
      this.focus(this.previewHeading);
    } catch (error) {
      this.showError(error, 'The decision preview could not be prepared.');
    } finally {
      this.busy.set(false);
    }
  }

  cancel(): void {
    this.preview.set(null);
    this.error.set(null);
    this.focus(this.reviewButton);
  }

  clear(): void {
    this.draft.set(EMPTY_DRAFT);
    this.cancel();
    this.focus(this.heading);
  }

  async confirm(approvalId?: string): Promise<void> {
    const preview = this.preview();
    if (!preview || this.busy()) return;
    const { detail, draft } = preview;
    if (detail.revision !== this.detail().revision) {
      this.requireFreshPreview();
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      if (preview.dossier) {
        const { request, prepared } = preview.dossier;
        const result = await firstValueFrom(this.dossiers.confirm(detail.project!, detail.subjectKey, {
          ...request, expectedRevision: prepared.revision, expectedFingerprint: prepared.fingerprint,
          confirmed: true,
        }));
        if (!result.success) throw result;
        const recorded = result.decisionStage === 'succeeded' && result.responses.some(response =>
          response.decisionId === detail.decisionId && response.selectedOptionIds.length === draft.ids.length
          && draft.ids.every(id => response.selectedOptionIds.includes(id)));
        if (!recorded) throw { message: result.error || 'The Dossier did not confirm the recorded choices.' };
        const response = result.responses.find(response => response.decisionId === detail.decisionId)!;
        this.complete({
          ...detail, dueState: 'decided', recordedChoice: { state: 'known', value: {
            optionIds: response.selectedOptionIds, reason: { state: 'known', value: response.comment },
            actor: request.actor, effect: 'recorded',
          } },
        });
      } else if (detail.delivery) {
        await this.submitDelivery(preview, draft.ids[0] as DeliveryAction, approvalId);
      } else {
        const task = decisionTaskLink(detail.owner)!;
        const result = await firstValueFrom(this.tasks.decideCard(task.id, draft.ids[0], draft.reason.trim(), undefined, {
          project: task.project, revision: detail.cardRevision!,
        }));
        if (result.decision?.status !== 'decided' || result.decision.chosenOptionId !== draft.ids[0])
          throw { message: 'The decision card did not confirm the selected choice.' };
        const decision = result.decision;
        const entry = decision.history?.at(-1);
        const confirmed: DecisionDetail = {
          ...detail, dueState: 'decided', recordedChoice: { state: 'known', value: {
            optionIds: [draft.ids[0]], reason: { state: 'known', value: decision.rationale },
            actor: decision.decidedBy, at: decision.decidedAt, effect: entry?.applyOutcome,
          } },
        };
        this.complete(confirmed);
      }
    } catch (error) {
      this.showError(error, 'The owner did not confirm the decision.');
      if (!detail.delivery && !staleDecision(error)) await this.checkOwnerHistory(detail);
    } finally {
      this.busy.set(false);
    }
  }

  private async submitDelivery(preview: Preview, action: DeliveryAction, approvalId?: string): Promise<void> {
    const { detail, draft, commandId } = preview;
    const command: DeliveryCommand = {
      occurrenceId: detail.occurrenceId, revision: detail.revision, idempotencyKey: commandId,
      reason: draft.reason.trim(), ...(action === 'send-back' ? { instruction: draft.instruction.trim() } : {}),
    };
    const receipt = await firstValueFrom(this.actions.submit(detail, action, command, approvalId));
    if (!receipt?.intent) throw receipt;
    if (staleDecision(receipt.failure)) this.requireFreshPreview();
    else if (receipt.status === 'applied' && receipt.effect) this.complete();
    else if (receipt.status !== 'pending-approval') {
      this.preview.set(null);
      this.focus(this.heading);
    }
  }

  private async checkOwnerHistory(detail: DecisionDetail): Promise<void> {
    try {
      const latest = await firstValueFrom(this.http.post<DecisionDetail>('/api/operator/attention/detail', decisionSubject(detail)));
      if (latest.dueState === 'decided' && evidenceValue(latest.recordedChoice)) {
        const choice = evidenceValue(latest.recordedChoice)!;
        this.complete({ ...latest, recordedChoice: { state: 'known', value: {
          ...choice, effectReason: choice.effectReason || this.error(),
        } } });
      }
    } catch {
      // The original owner error remains visible when history is also unavailable.
    }
  }

  private complete(detail?: DecisionDetail): void {
    this.preview.set(null);
    if (!this.lifetime.destroyed) this.finished.emit(detail);
  }

  private showError(error: unknown, fallback: string): void {
    if (staleDecision(error)) {
      this.requireFreshPreview();
      return;
    }
    this.error.set(decisionError(error, fallback));
  }

  private requireFreshPreview(): void {
    this.preview.set(null);
    this.stale.set(true);
    this.error.set(null);
    this.focus(this.heading);
  }

  refreshDetail(): void {
    this.refreshRequested.emit();
  }

  receiptUpdated(): void {
    const receipt = this.currentReceipt()?.receipt;
    if (receipt?.status === 'applied' && receipt.effect) this.complete();
    else if (receipt?.status !== 'pending-approval') this.cancel();
  }

  private focus(target: () => ElementRef<HTMLElement> | undefined): void {
    if (!this.lifetime.destroyed)
      afterNextRender(() => target()?.nativeElement.focus(), { injector: this.injector });
  }
}
