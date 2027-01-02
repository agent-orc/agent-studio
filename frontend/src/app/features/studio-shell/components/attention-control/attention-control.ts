import { ChangeDetectionStrategy, Component, DestroyRef, Injector, afterNextRender, computed, effect, inject, input, output, signal } from '@angular/core';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { TechnicalDetailsComponent } from '../../../../components/technical-details/technical-details';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { TaskReferenceNavigationService } from '../../../../services/task-reference-navigation.service';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { parseStudioRoute } from '../../../../core/navigation/studio-route';
import { withRouteSegment } from '../../../../core/navigation/url-hash.util';
import { NowTickService } from '../../../../services/now-tick.service';
import { BatchPanelComponent } from '../../../batch-gate/batch-panel/batch-panel';
import { enrollmentMemory, formatAccessTime, HOST_PURPOSE_LABELS } from '../../../access';
import { readinessPresentation } from '../../../acceptance-readiness';
import {
  OperatorAttentionService,
  R3CountsService,
  attentionActionLabel,
  attentionAge,
  attentionCard,
  attentionTarget,
  type AttentionClassSpec,
  type DecisionTaskLink,
  type OperatorAttentionItem,
} from '../../../operator-attention';
import { PendingReleaseNavigationService } from '../../../../services/pending-release-navigation.service';
import { WorkspaceOverlaysService, type WorkspaceSettingsSection } from '../../../../core/workspace/workspace-overlays.service';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { nameWithVisibleText } from '@studio/ui/utils/accessible-name';

/** The Needs you entry and the existing attention shortcuts. */
@Component({
  selector: 'app-attention-control',
  standalone: true,
  imports: [CountBadgeComponent, DialogComponent, StudioIconComponent, StatusIndicatorComponent, AppTooltipDirective, BatchPanelComponent, TechnicalDetailsComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './attention-control.html',
  styleUrl: './attention-control.scss',
})
export class AttentionControlComponent {
  private readonly confirm = inject(ConfirmDialogService);
  readonly dismissalError = signal(false);
  readonly dismissing = signal(false);
  readonly attention = inject(OperatorAttentionService);
  private readonly references = inject(TaskReferenceNavigationService);
  private readonly releases = inject(PendingReleaseNavigationService);
  private readonly clock = inject(NowTickService);
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly tabs = inject(StudioTabStateService);
  private readonly modalStack = inject(ModalStackService);
  private readonly injector = inject(Injector);
  private readonly projects = inject(ProjectLookupService);
  private returnFocus: HTMLElement | null = null;
  private cancelHandoff: (() => void) | null = null;
  readonly deskActive = input(false);
  readonly decisionsRequested = output<void>();
  private releaseModal: (() => void) | null = null;

  readonly overlapPending = signal<string | null>(null);
  readonly overlapError = signal<string | null>(null);
  readonly open = signal(false);
  readonly batchProject = signal<string | null>(null);
  private readonly openedAt = signal(Date.now());
  // Dynamic dependencies detach the shared clock while the list is closed.
  readonly now = computed(() => this.open() ? Math.max(this.openedAt(), this.clock.now()) : this.openedAt());
  private readonly r3 = inject(R3CountsService);
  readonly count = computed(() => this.r3.counts().decisionsTotal);
  readonly otherCount = computed(() => this.r3.counts().otherDecisionsCount);
  /** AGT-5403: each counter stays blank, in its own room, until its sources answered. */
  protected readonly countKnown = computed(() => this.r3.decisionsRead.loadedAt() !== null);
  protected readonly otherKnown = computed(() => this.attention.countRead.loadedAt() !== null);
  protected readonly noticesKnown = computed(() => this.attention.noticesRead.loadedAt() !== null);
  /** Only a known count or a reported gap tints the control. */
  protected readonly needsOperator = computed(() => (this.countKnown() && this.count() > 0)
    || (this.otherKnown() && this.otherCount() > 0) || this.partial());
  readonly reviewHostDrift = computed(() => this.attention.items().some(item => item.type === 'review-host.drift'));
  readonly sections = this.attention.sections;
  readonly enrollmentMemory = enrollmentMemory;
  readonly enrollmentTime = formatAccessTime;
  readonly enrollmentPurpose = HOST_PURPOSE_LABELS;
  readonly readinessPresentation = readinessPresentation;
  readonly partial = computed(() => this.attention.coverageLabel() === 'Partial coverage');
  /** Names the missing sources so the warning icon explains itself. */
  readonly triggerLabel = computed(() => {
    const count = this.count();
    const coverage = this.partial() ? `${this.attention.coverageLabel()} (${this.attention.coverageDetail()})`
      : this.attention.coverageLabel();
    if (!this.countKnown()) return coverage || 'Decisions are not available';
    if (count === 0 && this.otherCount() === 0 && this.attention.noticeCount() === 0) return coverage || 'Nothing needs you';
    const label = count ? `${count} ${count === 1 ? 'decision needs' : 'decisions need'} you` : 'No task decisions need you';
    const detail = this.reviewHostDrift() ? `${label}; review host differs from Stable` : label;
    return coverage ? `${detail}; ${coverage}` : detail;
  });
  /** Starts with the visible "Needs you <count>" (WCAG 2.5.3). */
  readonly accessibleName = computed(() => {
    const other = this.otherKnown() ? this.otherCount() : 0;
    const label = (this.countKnown() ? `Needs you ${this.count()}` : 'Needs you') + (other ? ` Other decisions ${other}` : '')
      + (this.noticesKnown() ? ` Notices ${this.attention.noticeCount()}` : ' Notices');
    return nameWithVisibleText(label, this.triggerLabel());
  });
  readonly closeBatch = () => this.batchProject.set(null);

  constructor() {
    this.attention.start();
    // Escape closes the list through the shared modal stack, wherever focus is.
    effect(() => {
      if (this.open() && !this.releaseModal) {
        this.releaseModal = this.modalStack.push('attention-list', () => this.close());
      } else if (!this.open() && this.releaseModal) {
        this.releaseModal();
        this.releaseModal = null;
      }
    });
    inject(DestroyRef).onDestroy(() => {
      this.attention.stop();
      this.cancelHandoff?.();
      this.releaseModal?.();
    });
  }

  openDecisions(): void {
    this.attention.refresh();
    this.decisionsRequested.emit();
  }

  toggle(): void {
    if (this.open()) {
      this.close();
      return;
    }
    this.cancelHandoff?.();
    this.returnFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    this.dismissalError.set(false);
    this.openedAt.set(Date.now());
    this.attention.setReadinessActive(true);
    this.attention.refresh();
    this.open.set(true);
    afterNextRender(() => document.querySelector<HTMLElement>('[data-testid="studio-attention-list"]')?.focus(),
      { injector: this.injector });
  }

  /** Closing by Escape or the close button returns focus to the opener. */
  close(restoreFocus = true): void {
    if (!this.open()) return;
    this.open.set(false);
    this.attention.setReadinessActive(false);
    if (restoreFocus) this.returnFocus?.focus();
    this.returnFocus = null;
  }

  card(item: OperatorAttentionItem): string | null {
    return attentionCard(item);
  }

  age(item: OperatorAttentionItem): string {
    return attentionAge(item.observedAt, this.now());
  }

  actionLabel(item: OperatorAttentionItem, spec: AttentionClassSpec): string {
    return attentionActionLabel(item, spec);
  }

  async dismiss(items: readonly OperatorAttentionItem[], label: string): Promise<void> {
    if (this.dismissing()) return;
    this.dismissing.set(true);
    this.dismissalError.set(false);
    try {
      const reason = await this.confirm.confirmWithReason({
        title: 'Dismiss group?', message: `${label} (${items.length}). New occurrences will appear again.`,
        confirmLabel: 'Dismiss', kind: 'primary', requireReason: { prompt: 'Reason', minLength: 1 },
      });
      if (reason) await this.attention.dismiss(items, reason);
    } catch {
      this.dismissalError.set(true);
      this.attention.refresh();
    } finally {
      this.dismissing.set(false);
    }
  }

  async runAnyway(item: OperatorAttentionItem): Promise<void> {
    if (this.overlapPending()) return;
    this.overlapPending.set(item.id);
    this.overlapError.set(null);
    try {
      await this.attention.runAnyway(item);
    } catch {
      this.overlapError.set('Run anyway could not be applied. The wait may have changed or access was refused. Refresh the list and try again.');
    } finally {
      this.overlapPending.set(null);
    }
  }

  act(item: OperatorAttentionItem, spec: AttentionClassSpec, task?: DecisionTaskLink): void {
    const target = attentionTarget(item, spec);
    this.close(false);
    switch (target) {
      case 'card':
        if (task && this.openLinkedTask(task, item.type !== 'environment.incident-open')) return;
        this.references.openReferenceOrNotify(attentionCard(item)!,
          { focusDecision: item.type !== 'environment.incident-open' });
        return;
      case 'access':
        this.openSettings('access');
        if (item.type === 'operator-approval.pending' || item.type === 'runner-enrollment.pending') {
          const href = item.evidence?.[0]?.href;
          if (href?.startsWith('/workspace/settings/access?')) window.location.hash = withRouteSegment(window.location.hash, href);
        }
        return;
      case 'team': {
        const route = parseStudioRoute('#' + (item.evidence?.[0]?.href ?? ''));
        this.tabs.open(route?.kind === 'team' ? route : { kind: 'team', teamMemberId: null, tab: 'manage' });
        return;
      }
      case 'release':
        this.releases.open(item.cardKey!);
        return;
      case 'operations':
        this.openOperations(item);
        return;
      case 'dossiers':
        if (item.project && item.dossierId) {
          this.tabs.open({ kind: 'workbench', projectName: item.project, workbenchId: item.dossierId,
            title: item.title || 'Dossier', key: item.cardKey || undefined });
        } else this.tabs.open({ kind: 'workbenches', projectName: item.project });
        return;
      case 'backups':
        this.openSettings('operations');
        this.revealBackups();
        return;
      case 'credentials':
        this.openSettings('credentials');
        return;
      case 'batch-gate':
        this.batchProject.set(item.project);
        return;
      case 'cli-usage':
        this.openSettings('caps');
        return;
      case 'hosts':
        this.openSettings('remote-hosts');
        if (item.type === 'review-host.drift' || item.type === 'provider.sign-in-required') {
          const href = item.type === 'review-host.drift'
            ? item.evidence?.find(link => link.label === 'Review host')?.href : item.evidence?.[0]?.href;
          if (href?.startsWith('/workspace/settings/environment?host=')) window.location.hash = withRouteSegment(window.location.hash, href);
        }
        return;
      case 'page-speed':
        this.tabs.open({ kind: 'welcome', page: 'insights' });
        this.revealPageSpeed();
        return;
      case 'activity':
        this.openActivity();
        return;
    }
  }

  openOperations(item: OperatorAttentionItem): void {
    if (!item.project) return;
    this.close(false);
    this.tabs.open({ kind: 'hub', projectName: item.project, section: 'operations' });
  }

  openActivity(): void {
    this.close(false);
    this.tabs.open({ kind: 'feed' });
  }

  openLinkedTask(task: DecisionTaskLink, focusDecision = false): boolean {
    const project = this.projects.allProjects().find(entry => entry.id === task.project);
    if (!project) return false;
    this.references.openCreatedTask(project.storageLocation, task.id, { focusDecision });
    return true;
  }

  followDecisionTask(task: DecisionTaskLink, event: MouseEvent): void {
    if (this.openLinkedTask(task)) event.preventDefault();
  }

  openStandingGrants(): void {
    this.openSettings('access');
    this.revealDestination(() => {
      const destination = document.getElementById('access-grants-title')
        ?? document.querySelector<HTMLElement>('[data-testid="access-owner-sign-in"] button');
      if (!destination) return false;
      destination.focus();
      return true;
    });
  }

  private revealBackups(): void {
    this.revealDestination(() => {
      const panel = document.querySelector<HTMLElement>('[data-testid="operations-backups"]');
      if (!panel) return false;
      panel.scrollIntoView({ block: 'start' });
      // Security loads above this block; reveal it again after that layout settles.
      return !panel.closest('[data-testid="workspace-operations"]')?.querySelector('app-loading-surface');
    });
  }

  private revealPageSpeed(): void {
    this.revealDestination(() => {
      const table = document.querySelector<HTMLElement>('[data-testid="page-speed"]');
      if (!table) return false;
      table.scrollIntoView({ block: 'start' });
      // The journeys load above the table; reveal it again after that layout settles.
      return !table.closest('[data-testid="workspace-journeys"]')?.querySelector('[role="status"]');
    });
  }

  /** A destination can render after its tab opens. */
  private revealDestination(reveal: () => boolean): void {
    this.cancelHandoff?.();
    if (reveal()) return;
    const observer = new MutationObserver(() => {
      if (reveal()) this.cancelHandoff?.();
    });
    const timeout = setTimeout(() => this.cancelHandoff?.(), 15_000);
    this.cancelHandoff = () => {
      observer.disconnect();
      clearTimeout(timeout);
      this.cancelHandoff = null;
    };
    observer.observe(document.body, { childList: true, subtree: true });
  }

  private openSettings(section: WorkspaceSettingsSection): void {
    this.overlays.open(section);
    this.tabs.open({ kind: 'workspace-settings' });
  }
}
