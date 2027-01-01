import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { formatAccessTime } from '../../models/access.model';
import { approvalDecisionSentence, approvalResult, approvalStateLabel, confirmationLevelLabel, needsSecondFactor } from '../../models/operator-approval.model';
import { OperatorApprovalsService, type ApprovalDecision } from '../../services/operator-approvals.service';
import { ApprovalExplanationComponent } from '../approval-explanation/approval-explanation';

/**
 * One approval that the Owner reads and decides where it is shown (AGT-5467).
 * A request at second factor asks for the factor first; the decision runs
 * right after it. What the decision binds is the same as on the Access page.
 */
@Component({
  selector: 'app-approval-decision',
  imports: [ApprovalExplanationComponent, OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './approval-decision.html',
  styleUrl: './approval-decision.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ApprovalDecisionComponent {
  readonly approvalId = input.required<string>();
  /** False where the page already shows the sentence as its heading. */
  readonly headline = input(true);
  /** The server recorded a decision of this approval. */
  readonly decided = output<void>();

  readonly service = inject(OperatorApprovalsService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly injector = inject(Injector);

  /** The decision that waits for the second factor. */
  readonly awaiting = signal<ApprovalDecision | null>(null);
  readonly verifying = signal(false);
  readonly approval = computed(() => this.service.approvals().find(entry => entry.id === this.approvalId()) ?? null);
  /** The waiting decision as the exact request the second factor confirms. */
  readonly purpose = computed<StepUpTarget | null>(() => {
    const approval = this.approval();
    const decision = this.awaiting();
    return approval && decision ? {
      ...this.service.request([{ id: approval.id, note: '' }], decision), action: STEP_UP_ACTIONS.operatorApprovalDecide,
      sentence: approvalDecisionSentence([approval], decision),
    } : null;
  });
  readonly error = computed(() => this.service.decisionErrors()[this.approvalId()] ?? null);
  readonly level = computed(() => confirmationLevelLabel(this.approval()?.level));
  readonly time = formatAccessTime;
  readonly stateText = approvalStateLabel;
  readonly resultText = approvalResult;

  constructor() {
    effect(() => {
      this.approvalId();
      untracked(() => {
        this.awaiting.set(null);
        void this.service.load();
      });
    });
  }

  pending(decision: ApprovalDecision): boolean {
    const active = this.service.pendingDecision();
    return !!active && active.ids.includes(this.approvalId()) && active.decision === decision;
  }

  async decide(decision: ApprovalDecision): Promise<void> {
    const approval = this.approval();
    if (!approval || !this.service.canDecide()) return;
    if (!needsSecondFactor(approval)) return this.run(decision);
    this.awaiting.set(decision);
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLInputElement>('app-owner-step-up input')?.focus(), { injector: this.injector });
  }

  async verified(): Promise<void> {
    const decision = this.awaiting();
    this.awaiting.set(null);
    if (decision) await this.run(decision);
  }

  private async run(decision: ApprovalDecision): Promise<void> {
    if (await this.service.decide(this.approvalId(), decision, '')) this.decided.emit();
  }
}
