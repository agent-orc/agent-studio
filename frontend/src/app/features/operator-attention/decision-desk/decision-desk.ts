import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injectable, Injector, afterNextRender, computed,
  effect, inject, input, linkedSignal, output, signal, untracked, viewChild,
} from '@angular/core';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { catchError, from, map, mergeMap, of, toArray } from 'rxjs';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { TechnicalDetailsComponent } from '../../../components/technical-details/technical-details';
import { FirstLoadComponent } from '../../../components/first-load/first-load';
import { ReadStatus, type FirstLoadRead } from '../../../utils/first-load';
import { ApprovalDecisionComponent, approvalIdFromOccurrence } from '../../access';
import type { TeamDecisionEntry } from '../../decision-records/decision-record';
import { TeamDecisionListComponent } from './team-decision-list/team-decision-list';
import { ChangeDecisionListComponent } from './change-decision-list/change-decision-list';
import { attentionActionLabel, attentionCard, attentionTarget } from '../models/operator-attention.model';
import { OperatorAttentionService, attentionReadDenied } from '../services/operator-attention.service';
import { DecisionEnrollmentComponent } from './decision-enrollment/decision-enrollment';
import { DecisionActionComponent } from './decision-action/decision-action';
import { DevelopStopLiftComponent } from './develop-stop-lift/develop-stop-lift';
import { PendingReleaseComponent } from './pending-release/pending-release';
import { PendingReleaseNavigationService } from '../../../services/pending-release-navigation.service';
import { PersonRequiredStepComponent } from './person-required-step/person-required-step';
import { DecisionBatchComponent } from './decision-batch/decision-batch';
import { DecisionActionService, decisionError } from './decision-action.service';
import { DecisionHistoryComponent } from './decision-history/decision-history';
import { DecisionDetailComponent } from '../decision-detail/decision-detail';
import { DecisionListCountComponent } from '../decision-list-count/decision-list-count';
import { decisionBatchCandidates, decisionQueue, hasStoredDecisionBatch, reconcileDecision, type DecisionQueueRow } from './decision-queue';
import {
  decisionChoiceEffect, decisionDetailQuery, decisionOptions, decisionSubject, decisionTaskLink, evidenceHref, evidenceValue,
  type DecisionDetail, type DecisionDetailQuery, type DecisionLink, type DecisionTaskLink,
} from './decision-detail';

import { TaskService } from '../../../services/task.service';
import { DecisionListReads } from '../decisions-area/decision-list-reads';
import { DecisionWaitingListComponent } from './decision-waiting-list/decision-waiting-list';
import { DecisionOwnerConfirmComponent } from './decision-owner-confirm/decision-owner-confirm';
import { DecisionRoundComponent } from './decision-round/decision-round';
import type { decisionWaitingGroups, WaitingRow } from './decision-waiting';

const DETAIL_PATH = '/api/operator/attention/detail';
type DeskView = 'open' | 'answered' | 'changes';
type DetailRead =
  | { state: 'ready'; detail: DecisionDetail }
  | { state: 'denied' | 'unavailable' };

@Injectable({ providedIn: 'root' })
class DecisionDeskReads {
  private readonly http = inject(HttpClient);
  private readonly inspected = new Map<string, DecisionDetailQuery>();
  private readonly confirmed = new Map<string, DecisionDetail>();

  read(query: DecisionDetailQuery, revision?: string) {
    return this.http.post<DecisionDetail>(DETAIL_PATH, revision ? { ...query, revision } : query).pipe(
      map((detail): DetailRead => {
        if (!detail || detail.occurrenceId !== query.occurrenceId || detail.subjectKind !== query.subjectKind
          || typeof detail.revision !== 'string') return { state: 'unavailable' };
        return { state: 'ready', detail };
      }),
      catchError((error: unknown) => of<DetailRead>({ state: attentionReadDenied(error) ? 'denied' : 'unavailable' })),
    );
  }

  remember(detail: DecisionDetail, type: string): void {
    if (type !== 'decision-card.opened' && !(detail.subjectKind === 'dossier' && detail.decisionId)) return;
    const query = decisionSubject(detail);
    this.inspected.set(JSON.stringify(query), query);
  }

  rememberOutcome(detail: DecisionDetail): void {
    const query = decisionSubject(detail);
    const key = JSON.stringify(query);
    this.inspected.set(key, query);
    this.confirmed.set(key, detail);
  }

  history() {
    return from(this.inspected.entries()).pipe(
      mergeMap(([key, query]) => this.read(query).pipe(map(result => {
        if (result.state === 'denied') return [];
        if (result.state === 'ready') {
          const detail = result.detail;
          return detail.dueState === 'decided' && evidenceValue(detail.recordedChoice)?.optionIds.length ? [detail] : [];
        }
        const confirmed = this.confirmed.get(key);
        return confirmed ? [confirmed] : [];
      })), 4),
      toArray(),
      map(results => results.flat().sort((a, b) =>
        (evidenceValue(b.recordedChoice)?.at || '').localeCompare(evidenceValue(a.recordedChoice)?.at || '')
          || a.occurrenceId.localeCompare(b.occurrenceId))),
    );
  }
}

@Component({
  selector: 'app-decision-desk',
  standalone: true,
  imports: [ApprovalDecisionComponent, CountBadgeComponent, FirstLoadComponent, DecisionBatchComponent, DatePipe, NgTemplateOutlet, DecisionActionComponent, DevelopStopLiftComponent, DecisionDetailComponent, DecisionEnrollmentComponent, DecisionHistoryComponent, DecisionListCountComponent, PendingReleaseComponent, PersonRequiredStepComponent, DisclosureMarkerComponent, DecisionOwnerConfirmComponent, DecisionRoundComponent, DecisionWaitingListComponent, StudioIconComponent, TeamDecisionListComponent, TechnicalDetailsComponent, ChangeDecisionListComponent],
  templateUrl: './decision-desk.html',
  styleUrl: './decision-desk.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionDeskComponent {
  readonly allowed = input.required<boolean>();
  readonly openShortcuts = output<void>();
  readonly showLog = output<void>();
  readonly openOwner = output<Pick<DecisionQueueRow, 'item' | 'spec'> & { task?: DecisionTaskLink }>();
  readonly openLinkedTask = output<{ task: DecisionTaskLink; event: MouseEvent }>();
  readonly openStandingGrants = output<void>();
  readonly attention = inject(OperatorAttentionService);
  private readonly reads = inject(DecisionDeskReads);
  protected readonly lists = inject(DecisionListReads);
  private readonly tasks = inject(TaskService);
  private readonly http = inject(HttpClient);
  readonly actions = inject(DecisionActionService);
  readonly journalEmpty = signal(false);
  protected readonly openedReceipt = signal<string | null>(null);
  readonly receiptError = signal<string | null>(null);
  readonly receiptLoading = signal(false);
  private readonly releaseNavigation = inject(PendingReleaseNavigationService);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly pageHeading = input<ElementRef<HTMLElement>>();
  private readonly questionHeading = viewChild<ElementRef<HTMLElement>>('questionHeading');
  private readonly pointPicker = viewChild<ElementRef<HTMLSelectElement>>('pointPicker');
  private readonly evidenceHeading = viewChild<ElementRef<HTMLElement>>('evidenceHeading');

  readonly view = input.required<DeskView>();
  readonly queue = input.required<readonly DecisionQueueRow[]>();
  readonly panels = input.required<ReturnType<typeof decisionWaitingGroups>>();
  /** Whether the panels come from an answer (AGT-5403). */
  readonly panelsRead = input.required<FirstLoadRead>();
  protected readonly visibleDecisions = computed(() => this.panels().flatMap(panel =>
    panel.groups.flatMap(group => group.rows.flatMap(row => row.decision ? [row.decision] : []))));
  protected readonly round = signal<WaitingRow | null>(null);
  protected readonly roundCurrent = computed(() => {
    const round = this.round();
    return !!round && this.panels().some(panel => panel.groups.some(group => group.rows.some(row =>
      row.id === round.id && row.since === round.since && row.action === round.action)));
  });
  /** AGT-5490: the cards the Owner asked to accept together. */
  protected readonly accepting = signal<readonly WaitingRow[] | null>(null);
  protected readonly teamOpen = signal(false);
  protected readonly teamEntries = signal<readonly TeamDecisionEntry[]>([]);
  protected readonly pinnedTeamEntries = computed(() => this.teamEntries().filter(entry => entry.pinned));
  protected readonly teamRead = new ReadStatus(() => this.retry.update(version => version + 1));
  readonly choiceEffect = decisionChoiceEffect;
  readonly actionKey = computed(() => {
    const detail = this.detail();
    return detail ? JSON.stringify([detail.project, detail.occurrenceId, detail.decisionId]) : null;
  });
  readonly notices = computed(() => decisionQueue(this.allowed() ? this.attention.notices() : []));
  /** AGT-4309: two or more Human Review occurrences can be answered as a group. */
  readonly batchable = computed(() => decisionBatchCandidates(this.queue()).length >= 2);
  /** A submitted group reconnects after a reload even when its occurrences have cleared. */
  readonly batchPending = signal(hasStoredDecisionBatch());
  readonly selectedId = linkedSignal({
    source: this.visibleDecisions,
    computation: reconcileDecision,
  });
  readonly selected = computed(() => this.queue().find(row => row.item.id === this.selectedId()));
  readonly point = linkedSignal<string | null>(() => {
    this.selectedId();
    return null;
  });
  private readonly dossier = linkedSignal<{ row: DecisionQueueRow; retry: number; read: DetailRead } | null>(() => {
    this.selectedId();
    return null;
  });
  readonly points = computed(() => {
    const dossier = this.dossier()?.read;
    return dossier?.state === 'ready' ? dossier.detail.decisionPoints ?? [] : [];
  });
  protected readonly retry = signal(0);
  private readonly selection = computed(() => {
    const row = this.selected();
    return row ? JSON.stringify([row.item.id, this.point()]) : null;
  });
  /** The default answer lists at most 50 entries per list; the reader can ask for all of them. */
  protected readonly allEntries = linkedSignal(() => {
    this.selection();
    return false;
  });
  private readonly result = signal<{ key: string; value: DetailRead } | null>(null);
  readonly current = computed(() => {
    const result = this.result();
    return result?.key === this.selection() ? result?.value : null;
  });
  readonly detail = computed(() => {
    const current = this.current();
    return current?.state === 'ready' ? current.detail : null;
  });
  /** AGT-5467: the approval the Owner decides here; anybody else sees who can act. */
  protected readonly approvalId = computed(() => {
    const detail = this.detail();
    const step = detail?.personStep;
    return step?.kind === 'approval' && step.status === 'required' && step.canAct ? approvalIdFromOccurrence(detail!.occurrenceId) : null;
  });
  readonly options = computed(() => {
    const detail = this.detail();
    return detail ? decisionOptions(detail) : [];
  });
  readonly recommendation = computed(() => evidenceValue(this.detail()?.recommendation));
  /** The recommendation repeats a stored reason of the same answer, which carries its own plain text. */
  protected plain(text: string | null | undefined): string | null | undefined {
    const delivery = this.detail()?.delivery;
    const source = [delivery?.stop, delivery?.readiness].find(row => row?.plainReason && row.reason === text);
    return source?.plainReason ?? text;
  }
  readonly recommendedLabel = computed(() => this.options().find(option => option.id === this.recommendation()?.optionId)?.label);
  readonly verifiedWork = computed(() => evidenceValue(this.detail()?.whatWaits));
  readonly ownerLabel = computed(() => {
    const row = this.selected();
    if (!row) return '';
    if (row.item.dossierId) return 'Open Dossier';
    if (row.item.type === 'human-review.ready') return row.spec.key === 'concept-review' ? 'Open concept review' : 'Open review card';
    if (row.item.type === 'decision-card.opened') return 'Open decision card';
    return attentionActionLabel(row.item, row.spec);
  });
  readonly evidenceOpen = linkedSignal(() => {
    this.selection();
    return false;
  });
  readonly noticesOpen = signal(false);
  readonly history = signal<readonly DecisionDetail[] | null>(null);
  readonly value = evidenceValue;
  readonly href = evidenceHref;
  readonly card = attentionCard;
  readonly actionLabel = attentionActionLabel;
  private manuallySelected: string | null = null;

  constructor() {
    effect(onCleanup => {
      if (!this.allowed()) return;
      this.retry();
      const request = this.http.get<TeamDecisionEntry[]>('/api/decision-records/team-changes').subscribe({
        next: entries => {
          this.teamEntries.set(Array.isArray(entries) ? entries : []);
          this.teamRead.succeed();
        },
        error: () => this.teamRead.fail(),
      });
      onCleanup(() => request.unsubscribe());
    });
    effect(onCleanup => {
      if (!this.allowed() || this.view() !== 'answered') return;
      const params = new URLSearchParams(location.search);
      const id = params.get('decisionReceipt');
      const project = params.get('decisionProject');
      if (!id || !project) return;
      this.openedReceipt.set(id);
      this.receiptError.set(null);
      this.receiptLoading.set(true);
      const subscription = untracked(() => this.actions.read(project, id).subscribe({
        next: () => this.receiptLoading.set(false),
        error: error => {
          this.receiptLoading.set(false);
          this.receiptError.set(decisionError(error, 'The receipt is unavailable or you do not have access.'));
        },
      }));
      onCleanup(() => subscription.unsubscribe());
    });

    effect(onCleanup => {
      const row = this.selected();
      if (!row?.item.dossierId || this.view() !== 'open') return;
      const retry = this.retry();
      // The unpointed DD-01 read resolves a single question or lists the open points.
      const subscription = this.reads.read(decisionDetailQuery(row.item)).subscribe(value => {
        if (value.state === 'ready') {
          const points = value.detail.decisionPoints ?? [];
          const previous = this.point();
          const next = points.find(point => point.id === previous)?.id ?? points[0]?.id ?? value.detail.decisionId ?? null;
          const active = document.activeElement;
          if ((previous && previous !== next && this.host.nativeElement.contains(active))
            || (!points.length && active === this.pointPicker()?.nativeElement)) {
            this.focusAfterRender();
          }
          this.point.set(next);
        }
        this.dossier.set({ row, retry, read: value });
      });
      onCleanup(() => subscription.unsubscribe());
    });

    effect(onCleanup => {
      const row = this.selected();
      const key = this.selection();
      const retry = this.retry();
      if (!row || row.item.enrollmentRequest || row.item.pendingRelease || row.item.teamStandstill || !key || this.view() !== 'open') return;
      const index = row.item.dossierId ? this.dossier() : null;
      if (row.item.dossierId && (index?.row !== row || index.retry !== retry)) return;
      const dossier = index?.read;
      const point = this.points().find(point => point.id === this.point());
      if (!dossier && retry && untracked(() => this.current()?.state !== 'ready')) this.result.set(null);
      const query = { ...decisionDetailQuery(row.item, point), ...(this.allEntries() ? { allEntries: true } : {}) };
      const read = dossier && !point ? of(dossier)
        : this.reads.read(query, dossier?.state === 'ready' ? dossier.detail.revision : undefined);
      const subscription = read.subscribe(value => {
        if (value.state === 'ready') {
          this.reads.remember(value.detail, row.item.type);
        }
        const lostEvidenceFocus = value.state !== 'ready'
          && untracked(() => this.current()?.state === 'ready')
          && this.host.nativeElement.contains(document.activeElement);
        this.result.set({ key, value });
        if (lostEvidenceFocus) this.focusAfterRender();
      });
      onCleanup(() => subscription.unsubscribe());
    });

    effect(onCleanup => {
      if (this.view() !== 'answered' || !this.allowed()) return;
      this.retry();
      this.history.set(null);
      const subscription = this.reads.history().subscribe(history => this.history.set(history));
      onCleanup(() => subscription.unsubscribe());
    });

    effect(() => {
      const id = this.selectedId();
      const allowed = this.allowed();
      untracked(() => {
        if (id !== null && this.manuallySelected === id) return;
        this.manuallySelected = null;
        const active = document.activeElement;
        if (this.view() === 'open' && (!allowed || this.host.nativeElement.contains(active) || active === document.body)) {
          this.focusAfterRender();
        }
      });
    });
    effect(() => {
      const key = this.releaseNavigation.requested();
      if (!key || !this.allowed() || this.view() !== 'open') return;
      const row = this.queue().find(entry => entry.item.pendingRelease && entry.item.cardKey?.toLowerCase() === key.toLowerCase());
      if (!row && this.attention.factsRead.state() === 'not-loaded') return;
      untracked(() => {
        this.releaseNavigation.answer(!!row);
        if (row) this.inspect(row.item.id);
      });
    });
    afterNextRender(() => this.focusSelection());
  }

  focusSelection(): void {
    (this.questionHeading() ?? this.pageHeading())?.nativeElement.focus({ preventScroll: true });
  }

  select(id: string): void {
    if (!this.queue().some(row => row.item.id === id)) return;
    this.manuallySelected = id;
    this.selectedId.set(id);
  }

  inspect(id: string): void {
    this.select(id);
    afterNextRender(() => this.questionHeading()?.nativeElement.focus(), { injector: this.injector });
  }

  refresh(): void {
    this.attention.refresh(true);
    this.tasks.refresh(true);
    this.lists.refresh();
    this.retry.update(version => version + 1);
  }

  actionFinished(detail?: DecisionDetail): void {
    if (detail) this.reads.rememberOutcome(detail);
    this.showLog.emit();
    this.refresh();
    this.focusAfterRender();
  }

  showEvidence(): void {
    this.evidenceOpen.set(true);
    afterNextRender(() => this.evidenceHeading()?.nativeElement.focus(), { injector: this.injector });
  }

  follow(link: DecisionLink, event: MouseEvent): void {
    if (event.button || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    const task = decisionTaskLink(link);
    if (task) this.openLinkedTask.emit({ task, event });
  }

  goToOwner(row: DecisionQueueRow): void {
    const task = attentionTarget(row.item, row.spec) === 'card' ? decisionTaskLink(this.detail()?.owner) : undefined;
    this.openOwner.emit({ item: row.item, spec: row.spec, task });
  }

  choiceLabel(detail: DecisionDetail, id: string): string {
    return detail.options.find(option => option.id === id)?.label ?? id;
  }

  private focusAfterRender(): void {
    afterNextRender(() => this.focusSelection(), { injector: this.injector });
  }
}
