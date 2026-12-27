import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { formatAccessTime } from '../../models/access.model';
import {
  approvalIdFromHash,
  approvalResult,
  approvalStateLabel,
  confirmationLevelLabel,
  instructionSourceLabel,
  isUntrustedSource,
  needsSecondFactor,
  orderedApprovals,
  requestLine,
  type OperatorApproval,
} from '../../models/operator-approval.model';
import { tierLabel } from '../../models/standing-grant.model';
import { AccessService } from '../../services/access.service';
import { OperatorApprovalsService, type ApprovalDecision } from '../../services/operator-approvals.service';

/**
 * Owner approval of operator requests (SM-5, decision SM-D8 option A, revised
 * by the Owner decision of 06.12.2026, AGT-4747). Each waiting request shows
 * its confirmation level, the operation, the exact request and its
 * parameters, the parameter digest the approval binds, the target, the
 * session or token, where the instruction came from, and the agent's reason.
 * A click request is decided with a click; a second-factor request asks for a
 * fresh second factor when the Owner confirms or denies it. Several selected
 * requests are decided together, with one second factor for all of them
 * (AGT-4748). A push link
 * (`#/workspace/settings/access?approval=<id>`) opens this list with that
 * request in focus.
 */
@Component({
  selector: 'app-access-operator-approvals',
  standalone: true,
  imports: [OwnerStepUpComponent, PendingButtonDirective, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-operator-approvals.component.html',
  styleUrl: './access-operator-approvals.component.scss',
})
export class AccessOperatorApprovalsComponent {
  readonly approvalsService = inject(OperatorApprovalsService);
  private readonly access = inject(AccessService);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  readonly time = formatAccessTime;
  readonly tierText = tierLabel;
  readonly sourceText = instructionSourceLabel;
  readonly untrusted = isUntrustedSource;
  readonly stateText = approvalStateLabel;
  readonly levelText = confirmationLevelLabel;
  readonly resultText = approvalResult;
  readonly line = requestLine;

  readonly notes = signal<Readonly<Record<string, string>>>({});
  readonly selected = signal<ReadonlySet<string>>(new Set());
  /** A decision that waits for the second factor the Owner is asked for. */
  readonly awaiting = signal<{ ids: readonly string[]; decision: ApprovalDecision } | null>(null);
  /** The request a push or feed link points at; the shell routes by hash, so the hash is the source. */
  readonly focused = signal<string | null>(approvalIdFromHash(window.location.hash));

  readonly ordered = computed(() => orderedApprovals(this.approvalsService.approvals()));
  readonly pending = computed(() => this.ordered().pending);
  readonly decided = computed(() => this.ordered().decided);
  readonly selectedIds = computed(() => this.pending().map(approval => approval.id).filter(id => this.selected().has(id)));
  readonly allSelected = computed(() => this.pending().length > 0 && this.selectedIds().length === this.pending().length);
  readonly unlistedErrors = computed(() => {
    const listed = new Set(this.approvalsService.approvals().map(approval => approval.id));
    return Object.entries(this.approvalsService.decisionErrors()).filter(([id]) => !listed.has(id));
  });
  /** The linked request when it is no longer waiting, so the Owner sees what became of it. */
  readonly focusedDecided = computed(() => {
    const id = this.focused();
    return id ? this.decided().find(approval => approval.id === id) ?? null : null;
  });
  /** Why no decision can be made right now, or `null`; every disabled Confirm and Deny names it. */
  readonly blockedReason = computed(() => {
    if (this.approvalsService.pendingDecision()) return 'Recording your decision. The buttons wait until Studio answers.';
    const state = this.approvalsService.state();
    if (state === 'loading') return 'Checking the current request state…';
    if (state !== 'ready') return 'The list could not be refreshed. Refresh approval requests before deciding.';
    return null;
  });
  readonly barHint = computed(() => {
    const blocked = this.blockedReason();
    if (blocked) return blocked;
    const ids = this.selectedIds();
    if (!ids.length) return 'Select requests to confirm or deny several at once.';
    const factor = this.pending().some(approval => ids.includes(approval.id) && needsSecondFactor(approval));
    return factor
      ? `${ids.length} selected. One second factor confirms or denies all of them.`
      : `${ids.length} selected, all at level Click: no second factor is needed.`;
  });
  /** The waiting decision as one action: the shown requests with their notes, for one confirmation. */
  readonly purpose = computed<StepUpTarget | null>(() => {
    const waiting = this.awaiting();
    if (!waiting) return null;
    const targets = this.pending().filter(approval => waiting.ids.includes(approval.id));
    if (!targets.length) return null;
    const verb = waiting.decision === 'approve' ? 'approve' : 'deny';
    const titles = targets.map(approval => approval.operationTitle).join(', ');
    return {
      ...this.approvalsService.request(this.decisions(targets), waiting.decision), action: STEP_UP_ACTIONS.operatorApprovalDecide,
      sentence: targets.length === 1
        ? `You confirm: ${verb} ${titles} for ${targets[0].principalName ?? targets[0].principalId}, ${requestLine(targets[0])}.`
        : `You confirm: ${verb} these ${targets.length} requests: ${titles}.`,
    };
  });

  constructor() {
    const follow = () => this.focused.set(approvalIdFromHash(window.location.hash));
    window.addEventListener('hashchange', follow);
    inject(DestroyRef).onDestroy(() => window.removeEventListener('hashchange', follow));
    effect(() => {
      const id = this.focused();
      if (!id || !this.approvalsService.approvals().some(approval => approval.id === id)) return;
      queueMicrotask(() => Array.from(this.host.nativeElement.querySelectorAll<HTMLElement>('[data-approval-id]'))
        .find(item => item.dataset['approvalId'] === id)?.scrollIntoView?.({ block: 'center' }));
    });
  }

  /** A user id as its display name; unknown values stay as they are. */
  person(value: string | null | undefined): string {
    if (!value) return '';
    const user = this.access.overview()?.users.find(candidate => candidate.id === value || candidate.username === value);
    return user?.displayName ?? value;
  }

  note(approval: OperatorApproval): string {
    return this.notes()[approval.id] ?? '';
  }

  setNote(approval: OperatorApproval, value: string): void {
    this.notes.update(current => ({ ...current, [approval.id]: value }));
  }

  toggle(approval: OperatorApproval, checked: boolean): void {
    this.selected.update(current => {
      const next = new Set(current);
      if (checked) next.add(approval.id); else next.delete(approval.id);
      return next;
    });
  }

  toggleAll(checked: boolean): void {
    this.selected.set(new Set(checked ? this.pending().map(approval => approval.id) : []));
  }

  /** True while this request alone is being decided this way: its row's button shows the pending state. */
  rowPending(approval: OperatorApproval, decision: ApprovalDecision): boolean {
    const active = this.approvalsService.pendingDecision();
    return !!active && active.ids.length === 1 && active.ids[0] === approval.id && active.decision === decision;
  }

  /** True while a selection of several requests is being decided this way. */
  bulkPending(decision: ApprovalDecision): boolean {
    const active = this.approvalsService.pendingDecision();
    return !!active && active.ids.length > 1 && active.decision === decision;
  }

  /** One request from its row. */
  decide(approval: OperatorApproval, decision: ApprovalDecision): Promise<void> {
    return this.request([approval.id], decision);
  }

  /** Every selected waiting request with one decision. */
  decideSelected(decision: ApprovalDecision): Promise<void> {
    return this.request(this.selectedIds(), decision);
  }

  /** The second factor was verified: a decision that waited for it runs now. */
  onVerified(): void {
    const waiting = this.awaiting();
    if (!waiting) return;
    this.awaiting.set(null);
    void this.run(waiting.ids, waiting.decision);
  }

  private async request(ids: readonly string[], decision: ApprovalDecision): Promise<void> {
    if (!this.approvalsService.canDecide() || !ids.length) return;
    const factor = this.pending().some(approval => ids.includes(approval.id) && needsSecondFactor(approval));
    if (factor) {
      this.awaiting.set({ ids, decision });
      afterNextRender(() => this.host.nativeElement.querySelector<HTMLInputElement>('[data-testid="access-approval-code"]')?.focus(),
        { injector: this.injector });
      return;
    }
    await this.run(ids, decision);
  }

  private decisions(targets: readonly OperatorApproval[]): { id: string; note: string }[] {
    return targets.map(approval => ({ id: approval.id, note: this.note(approval).trim() }));
  }

  private async run(ids: readonly string[], decision: ApprovalDecision): Promise<void> {
    if (!this.approvalsService.canDecide()) return;
    const targets = this.pending().filter(approval => ids.includes(approval.id));
    if (!targets.length) return;
    const items = this.decisions(targets);
    const decided = items.length === 1
      ? [await this.approvalsService.decide(items[0].id, decision, items[0].note)].filter(approval => !!approval)
      : await this.approvalsService.decideMany(items, decision);
    const done = new Set(decided.map(approval => approval!.id));
    if (!done.size) return;
    this.notes.update(current => Object.fromEntries(Object.entries(current).filter(([id]) => !done.has(id))));
    this.selected.update(current => new Set([...current].filter(id => !done.has(id))));
  }
}
