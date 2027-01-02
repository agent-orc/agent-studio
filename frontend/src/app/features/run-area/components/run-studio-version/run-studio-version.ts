import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, inject, linkedSignal, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, defer, map, of, switchMap, throwError, type Observable } from 'rxjs';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { FirstLoadComponent } from '../../../../components/first-load/first-load';
import { TaskService } from '../../../../services/task.service';
import { combineReads, firstLoad, settledBy } from '../../../../utils/first-load';
import { recentDeployRecords } from '../../models/run-deploy-records';
import { shortSha, studioInstallation } from '../../models/run-figures';
import type { RunMatrix, StudioInstance, StudioVersionSnapshot } from '../../models/run-sources';
import { studioAttempts, studioSteps, studioSubject } from '../../models/studio-version';
import { REFUSAL_CONSEQUENCE, historyRow, holdNotice, stateLabel, subjectNotice, yourPart, zoneTime } from '../../models/studio-version-text';
import { RunStudioHistoryComponent } from '../run-studio-history/run-studio-history';
import { RunStudioStepsComponent } from '../run-studio-steps/run-studio-steps';

const ROUTE = '/api/operations/studio-version';
const REFRESH_MS = 30_000;
const FIRST_CARDS = 4;

type Action = 'hold' | 'refuse' | 'start';

/**
 * Delivery, tab Studio version (AGT-5538): the next version of Studio, its
 * cards, its eight steps, the hold and the earlier versions. The page starts
 * nothing by itself. The stored state and its decision come from
 * `GET /api/operations/studio-version`, progress and history from the deploy
 * records and the run reports.
 */
@Component({
  selector: 'app-run-studio-version',
  imports: [AppTooltipDirective, DisclosureMarkerComponent, FirstLoadComponent, PendingButtonDirective, RunStudioHistoryComponent, RunStudioStepsComponent, StatusIndicatorComponent],
  templateUrl: './run-studio-version.html',
  styleUrl: './run-studio-version.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RunStudioVersionComponent {
  private readonly http = inject(HttpClient);
  private readonly tasks = inject(TaskService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly outcome = viewChild.required<ElementRef<HTMLElement>>('outcomeMessage');

  protected readonly versionRead = firstLoad(this.http.get<StudioVersionSnapshot>(ROUTE), REFRESH_MS);
  protected readonly recordsRead = firstLoad(recentDeployRecords(this.http), REFRESH_MS);
  /** The source project of the installation; it does not change, so the matrix is read until it names one. */
  private project: string | null = null;
  private readonly source$ = defer(() => this.project ? of(this.project) : this.http.get<RunMatrix>('/api/deploy/matrix').pipe(
    map(matrix => this.project = studioInstallation(matrix)?.project ?? null)));
  protected readonly instanceRead = firstLoad(this.source$.pipe(switchMap(project => project ? this.readInstance(project) : of(null))), REFRESH_MS);
  /** The page waits for all three once, so that its state does not change right after it appears. */
  protected readonly pageRead = settledBy(settledBy(this.versionRead, this.recordsRead), this.instanceRead);
  protected readonly reportsRead = combineReads(this.recordsRead, this.instanceRead);

  /** The answer to a change counts at once; the next read replaces it. */
  protected readonly snapshot = linkedSignal(() => this.versionRead.value());
  private readonly nowMs = computed(() => Math.max(this.versionRead.loadedAt() ?? 0, this.recordsRead.loadedAt() ?? 0, this.instanceRead.loadedAt() ?? 0));

  protected readonly live = computed(() => {
    const live = this.instanceRead.value()?.live;
    return live ? { version: live.version, commit: live.commitSha, since: live.liveSinceUtc } : null;
  });
  private readonly attempts = computed(() => studioAttempts(this.recordsRead.value()?.items ?? [], this.instanceRead.value()));
  protected readonly subject = computed(() => {
    const snapshot = this.snapshot();
    return snapshot && studioSubject(snapshot, this.attempts());
  });
  protected readonly zone = computed(() => this.snapshot()?.settings.timeZone ?? 'UTC');
  protected readonly state = computed(() => stateLabel(this.subject()?.state ?? 'nothing'));
  protected readonly notices = computed(() => {
    const snapshot = this.snapshot();
    const subject = this.subject();
    if (!snapshot || !subject) return [];
    const hold = holdNotice(snapshot);
    const own = subjectNotice(subject, snapshot);
    return [...hold ? [{ id: 'hold', ...hold }] : [], ...own ? [{ id: `state-${subject.state}`, ...own }] : []];
  });
  protected readonly steps = computed(() => {
    const subject = this.subject();
    return subject ? studioSteps(subject, this.attempts(), this.nowMs()) : [];
  });
  protected readonly stepNotes = computed(() => this.steps().filter(step => step.current && step.note)
    .map(step => ({ name: step.name, note: step.note! })));
  protected readonly part = computed(() => {
    const snapshot = this.snapshot();
    const subject = this.subject();
    return snapshot && subject ? yourPart(subject, snapshot) : [];
  });
  protected readonly history = computed(() => this.attempts().map(attempt => historyRow(attempt, this.live()?.commit ?? null, this.zone())));

  private readonly cardTexts = computed(() => {
    const instance = this.instanceRead.value();
    const texts = new Map(Object.values(this.tasks.grouped()).flat().flatMap(task => task.key ? [[task.key.toUpperCase(), task.title] as const] : []));
    for (const card of [...instance?.live?.cards ?? [], ...instance?.notLiveYet ?? []]) if (card.title) texts.set(card.key.toUpperCase(), card.title);
    return texts;
  });
  /** Cards of the version with their text; null when no source names them. */
  protected readonly cards = computed(() => {
    const subject = this.subject();
    const keys = subject?.next?.cards ?? subject?.attempt?.cards ?? null;
    return keys?.map(key => ({ key, text: this.cardTexts().get(key.toUpperCase()) ?? null })) ?? null;
  });
  protected readonly cardsDetail = computed(() => this.subject()?.next?.cardsDetail ?? this.subject()?.attempt?.cardsDetail ?? null);
  protected readonly allCards = signal(false);
  protected readonly shownCards = computed(() => this.allCards() ? this.cards() ?? [] : (this.cards() ?? []).slice(0, FIRST_CARDS));
  protected readonly moreCards = computed(() => (this.cards()?.length ?? 0) - FIRST_CARDS);

  protected readonly busy = signal<Action | null>(null);
  private readonly wantedHold = signal<boolean | null>(null);
  protected readonly held = computed(() => this.wantedHold() ?? this.snapshot()?.settings.hold.on ?? false);
  /** Two ways back stop new versions without the stored hold. Turning it off releases them. */
  protected readonly heldByWaysBack = computed(() => !this.snapshot()?.settings.hold.on && this.snapshot()?.decision?.reason === 'two-ways-back');
  protected readonly refusal = computed(() => {
    const commit = this.subject()?.next?.commit;
    return this.snapshot()?.settings.refused.find(entry => entry.commit === commit) ?? null;
  });
  /** Only the stored next version can be refused, and only before the server switches. */
  protected readonly canRefuse = computed(() => !!this.snapshot()?.canWrite && !!this.subject()?.next
    && (this.refusal() !== null || !this.steps().some(step => step.name === 'Switch' && ['Running', 'Done', 'Failed'].includes(step.label))));
  protected readonly canStart = computed(() => !!this.snapshot()?.canWrite && this.subject()?.state === 'owner');
  protected readonly message = signal('');
  protected readonly error = signal('');

  protected readonly consequence = REFUSAL_CONSEQUENCE;
  protected readonly sha = shortSha;
  protected readonly at = (iso: string | null | undefined) => zoneTime(iso, this.zone());

  protected setHold(on: boolean): void {
    if (this.busy()) return;
    this.wantedHold.set(on);
    this.save('hold', this.http.put<StudioVersionSnapshot>(`${ROUTE}/hold`, { on }),
      on ? 'New versions are on hold.' : 'The hold is off.');
  }

  protected toggleRefusal(): void {
    const commit = this.subject()?.next?.commit;
    if (!commit) return;
    const url = `${ROUTE}/refused/${commit}`;
    if (this.refusal()) this.save('refuse', this.http.delete<StudioVersionSnapshot>(url), 'The refusal is taken back.');
    else this.save('refuse', this.http.put<StudioVersionSnapshot>(url, {}), 'This version is refused. It does not go live.');
  }

  protected start(): void {
    const commit = this.subject()?.next?.commit;
    if (commit) this.save('start', this.http.post<StudioVersionSnapshot>(`${ROUTE}/start`, { commit }), 'Your start is recorded.');
  }

  private save(action: Action, request: Observable<StudioVersionSnapshot>, done: string): void {
    if (this.busy()) return;
    this.busy.set(action);
    this.message.set('');
    this.error.set('');
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: snapshot => {
        this.snapshot.set(snapshot);
        this.settle(done);
        // The start button is gone now; its result takes the focus.
        if (action === 'start') this.outcome().nativeElement.focus();
      },
      error: (failure: HttpErrorResponse) => {
        this.settle('');
        this.error.set(`The change was not saved. ${failure.error?.message ?? failure.error?.error ?? 'Studio gave no answer.'}`);
      },
    });
  }

  private settle(message: string): void {
    this.busy.set(null);
    this.wantedHold.set(null);
    this.message.set(message);
    // Reads again now, which also ends a read that began before the change.
    this.versionRead.retry();
  }

  /** The project route answers 404 on an installation that does not know its own source project. */
  private readInstance(project: string): Observable<StudioInstance | null> {
    return this.http.get<StudioInstance>(`/api/projects/${encodeURIComponent(project)}/deploy/instance`).pipe(
      catchError((failure: HttpErrorResponse) => failure.status === 404 ? of(null) : throwError(() => failure)));
  }
}
