import { HttpClient } from '@angular/common/http';
import {
  ChangeDetectionStrategy, Component, ElementRef, Injectable, Injector, afterNextRender, computed,
  effect, inject, input, linkedSignal, output, signal, untracked, viewChild,
} from '@angular/core';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { catchError, from, map, mergeMap, of, toArray } from 'rxjs';
import { CountBadgeComponent } from '@studio/ui/components/count-badge/count-badge.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { enrollmentMemory, formatAccessTime, HOST_PURPOSE_LABELS } from '../../access';
import { attentionActionLabel, attentionCard, attentionTarget } from '../models/operator-attention.model';
import { OperatorAttentionService, attentionReadDenied } from '../services/operator-attention.service';
import { DecisionDetailComponent } from '../decision-detail/decision-detail';
import { decisionQueue, reconcileDecision, type DecisionQueueRow } from './decision-queue';
import {
  decisionDetailQuery, decisionOptions, decisionTaskLink, evidenceHref, evidenceValue,
  type DecisionDetail, type DecisionDetailQuery, type DecisionLink, type DecisionTaskLink,
} from './decision-detail';

const DETAIL_PATH = '/api/operator/attention/detail';
type DetailRead =
  | { state: 'ready'; detail: DecisionDetail }
  | { state: 'denied' | 'unavailable' };

@Injectable({ providedIn: 'root' })
class DecisionDeskReads {
  private readonly http = inject(HttpClient);
  private readonly inspected = new Map<string, DecisionDetailQuery>();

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

  remember(query: DecisionDetailQuery, detail: DecisionDetail, type: string): void {
    if (type === 'decision-card.opened') {
      this.inspected.set(JSON.stringify(query), query);
    } else if (query.subjectKind === 'dossier' && detail.decisionId) {
      const point = { ...query, occurrenceId: `dossier|${query.subjectKey}|${detail.decisionId}`, decisionId: detail.decisionId };
      this.inspected.set(JSON.stringify(point), point);
    }
  }

  history() {
    // DD-01 resolves known subjects, including settled native choices and answered Dossier points.
    return from(this.inspected.values()).pipe(
      mergeMap(query => this.read(query), 4),
      toArray(),
      map(results => results.flatMap(result => result.state === 'ready' && result.detail.dueState === 'decided'
        && evidenceValue(result.detail.recordedChoice)?.optionIds.length ? [result.detail] : [])
        .sort((a, b) => (evidenceValue(b.recordedChoice)?.at || '').localeCompare(evidenceValue(a.recordedChoice)?.at || '')
          || a.occurrenceId.localeCompare(b.occurrenceId))),
    );
  }
}

@Component({
  selector: 'app-decision-desk',
  standalone: true,
  imports: [CountBadgeComponent, DatePipe, NgTemplateOutlet, DecisionDetailComponent, DisclosureMarkerComponent, SegmentedControlComponent, StudioIconComponent],
  templateUrl: './decision-desk.html',
  styleUrl: './decision-desk.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DecisionDeskComponent {
  readonly allowed = input.required<boolean>();
  readonly openShortcuts = output<void>();
  readonly openOwner = output<Pick<DecisionQueueRow, 'item' | 'spec'> & { task?: DecisionTaskLink }>();
  readonly openLinkedTask = output<{ task: DecisionTaskLink; event: MouseEvent }>();
  readonly openStandingGrants = output<void>();
  readonly attention = inject(OperatorAttentionService);
  private readonly reads = inject(DecisionDeskReads);
  private readonly injector = inject(Injector);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly pageHeading = viewChild<ElementRef<HTMLElement>>('pageHeading');
  private readonly questionHeading = viewChild<ElementRef<HTMLElement>>('questionHeading');
  private readonly pointPicker = viewChild<ElementRef<HTMLSelectElement>>('pointPicker');
  private readonly evidenceHeading = viewChild<ElementRef<HTMLElement>>('evidenceHeading');

  readonly view = signal<'open' | 'answered'>('open');
  readonly views = computed<readonly SegmentedOption<'open' | 'answered'>[]>(() => [
    { value: 'open', label: `Open ${this.queue().length}`, testid: 'decision-open-count' },
    { value: 'answered', label: 'Answered' },
  ]);
  readonly queue = computed(() => decisionQueue(this.allowed() ? this.attention.decisions() : []));
  readonly notices = computed(() => decisionQueue(this.allowed() ? this.attention.notices() : []));
  readonly selectedId = linkedSignal({
    source: this.queue,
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
  private readonly retry = signal(0);
  private readonly selection = computed(() => {
    const row = this.selected();
    return row ? JSON.stringify([row.item.id, this.point()]) : null;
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
  readonly options = computed(() => {
    const detail = this.detail();
    return detail ? decisionOptions(detail) : [];
  });
  readonly recommendation = computed(() => evidenceValue(this.detail()?.recommendation));
  readonly recommendedLabel = computed(() => this.options().find(option => option.id === this.recommendation()?.optionId)?.label);
  readonly verifiedWork = computed(() => evidenceValue(this.detail()?.whatWaits));
  readonly ownerLabel = computed(() => {
    const row = this.selected();
    if (!row) return '';
    if (row.item.dossierId) return 'Open Dossier';
    if (row.item.type === 'human-review.ready') return 'Open review card';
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
  readonly enrollmentMemory = enrollmentMemory;
  readonly enrollmentTime = formatAccessTime;
  readonly enrollmentPurpose = HOST_PURPOSE_LABELS;
  private manuallySelected: string | null = null;

  constructor() {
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
      if (!row || row.item.enrollmentRequest || !key || this.view() !== 'open') return;
      const index = row.item.dossierId ? this.dossier() : null;
      if (row.item.dossierId && (index?.row !== row || index.retry !== retry)) return;
      const dossier = index?.read;
      const point = this.points().find(point => point.id === this.point());
      if (!dossier && retry && untracked(() => this.current()?.state !== 'ready')) this.result.set(null);
      const query = decisionDetailQuery(row.item, point);
      const read = dossier && !point ? of(dossier)
        : this.reads.read(query, dossier?.state === 'ready' ? dossier.detail.revision : undefined);
      const subscription = read.subscribe(value => {
        if (value.state === 'ready') {
          this.reads.remember(query, value.detail, row.item.type);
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
    afterNextRender(() => this.focusSelection());
  }

  focusSelection(): void {
    (this.questionHeading() ?? this.pageHeading())?.nativeElement.focus();
  }

  select(id: string): void {
    if (!this.queue().some(row => row.item.id === id)) return;
    this.manuallySelected = id;
    this.selectedId.set(id);
  }

  onQueueKey(event: KeyboardEvent, id: string): void {
    const rows = this.queue();
    const index = rows.findIndex(row => row.item.id === id);
    const offsets: Record<string, number> = {
      ArrowDown: (index + 1) % rows.length,
      ArrowUp: (index + rows.length - 1) % rows.length,
      Home: 0,
      End: rows.length - 1,
    };
    const next = rows[offsets[event.key]];
    if (!next) return;
    event.preventDefault();
    this.select(next.item.id);
    const buttons = this.host.nativeElement.querySelectorAll<HTMLButtonElement>('[data-testid="decision-queue-row"]');
    buttons[offsets[event.key]]?.focus();
  }

  refresh(): void {
    this.attention.refresh(true);
    this.retry.update(version => version + 1);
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
