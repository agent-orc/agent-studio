import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, effect, inject, signal } from '@angular/core';
import { finalize, firstValueFrom, type Subscription } from 'rxjs';
import { groupAttention, isAttentionDecision, type OperatorAttentionItem, type OperatorAttentionResponse } from '../models/operator-attention.model';
import type { AcceptanceReadinessItem, AcceptanceReadinessReport } from '../../acceptance-readiness';
import { credentialNeedsAttention, CredentialInventoryService, type CredentialInventory } from '../../credentials/credential-inventory.service';
import { isBackupOverview, type BackupOverview } from '../../backups/backup-status.model';
import { ProjectDocsService } from '../../../services/project-docs.service';
import { TaskService } from '../../../services/task.service';
import { ReadStatus, settledBy, type FirstLoadRead } from '../../../utils/first-load';

const POLL_INTERVAL_MS = 15_000;
type ReadSource = 'attention' | 'backups' | 'dossiers' | 'credentials';
type CoverageState = 'pending' | 'current' | 'unavailable' | 'stale' | 'denied';

/**
 * The attention list (AGT-3576): the open facts of the operator decision
 * stream, read as one current list. The header counts each section separately.
 */
@Injectable({ providedIn: 'root' })
export class OperatorAttentionService {
  private readonly http = inject(HttpClient);
  private readonly inventory = inject(CredentialInventoryService);
  private readonly docs = inject(ProjectDocsService);
  private readonly tasks = inject(TaskService);
  private readonly _facts = signal<readonly OperatorAttentionItem[]>([]);
  private readonly _dossiers = signal<readonly OperatorAttentionItem[]>([]);
  private readonly _archivedProjects = signal<ReadonlySet<string>>(new Set());
  private readonly _backup = signal<OperatorAttentionItem | null>(null);
  private readonly reads: Record<ReadSource, ReadStatus> = {
    attention: new ReadStatus(() => this.refresh()),
    backups: new ReadStatus(() => this.refresh()),
    dossiers: new ReadStatus(() => this.refresh()),
    credentials: new ReadStatus(() => this.inventory.load()),
  };
  private readonly _denied = signal<ReadonlySet<ReadSource>>(new Set());
  private readonly _coverage = computed<Record<ReadSource, CoverageState>>(() => ({
    attention: this.coverageOf('attention'), backups: this.coverageOf('backups'),
    dossiers: this.coverageOf('dossiers'), credentials: this.coverageOf('credentials'),
  }));
  private readonly _credentials = signal<CredentialInventory | null>(null);
  private readonly _readiness = signal<ReadonlyMap<string, AcceptanceReadinessItem>>(new Map());
  private readonly _readinessChecked = signal(false);
  private readonly _readinessLoading = signal(false);
  private readonly _readinessError = signal(false);
  private readinessActive = false;
  private readinessInFlight = false;
  private readinessQueued = false;
  private readinessVersion = 0;
  private timer: ReturnType<typeof setInterval> | null = null;
  private inFlight = false;
  private readOutdated = false;
  private backupInFlight = false;
  private dossierRead?: Subscription;
  private lastDossierRead = 0;

  readonly items = computed<readonly OperatorAttentionItem[]>(() => [
    ...this._facts().filter(item => !item.project || !this._archivedProjects().has(item.project.toLowerCase())),
    ...this._dossiers().filter(item => !item.project || !this._archivedProjects().has(item.project.toLowerCase())),
    ...(this._backup() ? [this._backup()!] : []),
    ...((this._credentials()?.items ?? [])
      .filter(credentialNeedsAttention)
      .map(item => ({
        id: `installation.credential|${item.id}`, type: 'installation.credential', project: null,
        cardKey: null, cards: [], title: item.label,
        reason: item.detail || `Credential ${item.state}.`,
        observedAt: this._credentials()!.generatedAt, suggestedOperations: [],
      }))),
  ]);
  readonly coverage = computed(() => [
    { source: 'Attention', state: this._coverage().attention },
    { source: 'Backups', state: this._coverage().backups },
    { source: 'Dossiers', state: this._coverage().dossiers },
    { source: 'Credentials', state: this._coverage().credentials },
  ]);
  readonly decisionsPending = computed(() => this._coverage().attention === 'pending' || this._coverage().dossiers === 'pending');
  readonly decisionsDenied = computed(() => this._coverage().attention === 'denied' || this._coverage().dossiers === 'denied');
  readonly decisionCoverageIncomplete = computed(() => this._coverage().attention !== 'current' || this._coverage().dossiers !== 'current');
  readonly complete = computed(() => this.coverage().every(source => source.state === 'current'));
  readonly coverageLabel = computed(() => this.complete() ? ''
    : this.coverage().some(source => ['stale', 'unavailable', 'denied'].includes(source.state))
      ? 'Partial coverage' : 'Checking coverage');
  readonly coverageDetail = computed(() => this.coverage().filter(source => source.state !== 'current')
    .map(source => `${source.source}: ${source.state}`).join('; '));

  /** Whether the attention facts come from an answer (AGT-5403). */
  readonly factsRead: FirstLoadRead = this.reads.attention;
  /** The same for `count`, which also holds the open Dossier decisions. */
  readonly countRead = settledBy(this.reads.attention, this.reads.dossiers);
  /** The same for `noticeCount`, which also holds backups and credentials. */
  readonly noticesRead = settledBy(settledBy(this.reads.attention, this.reads.backups), this.reads.credentials);
  readonly decisions = computed(() => this.items().filter(isAttentionDecision));
  readonly count = computed(() => this.decisions().length);
  readonly notices = computed(() => this.items().filter(item => !isAttentionDecision(item)));
  readonly noticeCount = computed(() => this.notices().length);
  readonly sections = computed(() => [
    { label: 'Decisions', groups: groupAttention(this.decisions()) },
    { label: 'Notices', groups: groupAttention(this.notices()) },
  ]);
  readonly reviewCount = computed(() => this._facts().filter(item => item.type === 'human-review.ready'
    && (!item.project || !this._archivedProjects().has(item.project.toLowerCase()))).length);
  readonly readyCount = computed(() => this._facts().filter(item => item.type === 'human-review.ready'
    && (!item.project || !this._archivedProjects().has(item.project.toLowerCase()))
    && this.readinessFor(item)?.readiness === 'ready').length);
  readonly readinessChecked = this._readinessChecked.asReadonly();
  readonly readinessLoading = this._readinessLoading.asReadonly();
  readonly readinessError = this._readinessError.asReadonly();

  constructor() {
    // Inventory clears its own value on error. Keep the last successful facts in this projection.
    effect(() => {
      const inventory = this.inventory.inventory();
      const state = this.inventory.state();
      if (state === 'unsupported') {
        this._credentials.set(null);
        this.recordRead('credentials', true);
      } else if (state === 'ready' && inventory) {
        this._credentials.set(inventory);
        this.recordRead('credentials', true);
      } else if (state === 'unavailable') this.recordRead('credentials', false);
    });
  }

  async dismiss(items: readonly OperatorAttentionItem[], reason: string): Promise<void> {
    const ids = items.map(item => item.id);
    await firstValueFrom(this.http.post('/api/operator/attention/dismiss', { ids, reason }));
    this.settle(ids);
  }

  async runAnyway(item: OperatorAttentionItem): Promise<void> {
    if (!item.project) return;
    await firstValueFrom(this.http.post(`/api/projects/${encodeURIComponent(item.project)}/dispatch/run-anyway`, { fact: item.id }));
    this.settle([item.id]);
  }

  /** AGT-5389: releases the finished card of a pending release; a refused call keeps the item. */
  async release(item: OperatorAttentionItem): Promise<void> {
    if (!item.pendingRelease) return;
    await firstValueFrom(this.tasks.setTaskReleased(item.pendingRelease.jobId, true, item.pendingRelease.watchPath));
    this.settle([item.id]);
  }

  /** Drops answered items. */
  private settle(ids: readonly string[]): void {
    this._facts.update(facts => facts.filter(item => !ids.includes(item.id)));
    this.readAgain();
  }

  /** Reads the facts after a change; the answer to a read that began before it is dropped. */
  readAgain(): void {
    this.readOutdated = this.inFlight;
    this.refresh();
  }

  setArchivedProjects(names: readonly string[]): void {
    this._archivedProjects.set(new Set(names.map(name => name.toLowerCase())));
  }

  readinessFor(item: OperatorAttentionItem): AcceptanceReadinessItem | null {
    return item.project && item.cardKey
      ? this._readiness().get(readinessKey(item.project, item.cardKey)) ?? null : null;
  }

  /** Completion previews run only while the owner has the list open. */
  setReadinessActive(active: boolean): void {
    if (this.readinessActive === active) return;
    this.readinessActive = active;
    this.readinessVersion++;
    if (active) {
      this._readiness.set(new Map());
      this._readinessChecked.set(false);
      this._readinessError.set(false);
    } else {
      this.readinessQueued = false;
      this._readinessLoading.set(false);
    }
  }

  start(): void {
    if (this.timer !== null) return;
    this.inventory.ensureLoaded();
    this.refresh();
    this.timer = setInterval(() => {
      if (!document.hidden) this.refresh();
    }, POLL_INTERVAL_MS);
  }

  stop(): void {
    if (this.timer === null) return;
    clearInterval(this.timer);
    this.timer = null;
    this.setReadinessActive(false);
  }

  /** The desk forces a fresh snapshot after an answer, even during a poll. */
  refresh(force = false): void {
    if (force && this.inFlight) this.readOutdated = true;
    const dossierDue = Date.now() - this.lastDossierRead >= 30_000;
    const readingDossiers = this.dossierRead && !this.dossierRead.closed;
    if (force || (dossierDue && !readingDossiers)) {
      const refreshList = force || (this.readinessActive && this.lastDossierRead > 0);
      this.dossierRead?.unsubscribe();
      this.lastDossierRead = Date.now();
      this.dossierRead = this.docs.getDossierList({ refresh: refreshList }).subscribe({
        next: list => {
          if (!Array.isArray(list?.items)) {
            this.recordRead('dossiers', false);
            this.lastDossierRead = 0;
            return;
          }
          this.recordRead('dossiers', true);
          const dossiers = list.items
            .filter(dossier => dossier.status === 'decision-pending' && (dossier.openDecisionCount ?? 1) > 0)
            .map(dossier => {
              const { projectName, openDecisionCount: count } = dossier;
              return {
                id: `dossier|${projectName}|${dossier.id}`, type: 'dossier.decision-open',
                project: projectName, cardKey: dossier.key ?? null, cards: [],
                title: dossier.title, dossierId: dossier.id,
                reason: count == null ? 'Decision count not observed. Open the Dossier to inspect its questions.'
                  : `${count} open ${count === 1 ? 'decision' : 'decisions'}`,
                observedAt: dossier.updatedAtUtc, suggestedOperations: [],
              };
            });
          if (!sameRows(this._dossiers(), dossiers)) this._dossiers.set(dossiers);
        },
        error: (error: unknown) => {
          if (attentionReadDenied(error)) this._dossiers.set([]);
          this.recordRead('dossiers', false, attentionReadDenied(error));
          this.lastDossierRead = 0;
        },
      });
    }
    if (!this.backupInFlight) {
      this.backupInFlight = true;
      this.http.get<BackupOverview>('/api/operator/backups').subscribe({
        next: value => {
          this.backupInFlight = false;
          if (!isBackupOverview(value)) {
            this.recordRead('backups', false);
            return;
          }
          this.recordRead('backups', true);
          const needsAttention = value.state === 'disabled' || value.state === 'not-configured' || value.stale;
          this._backup.set(needsAttention ? {
            id: 'installation.backups', type: 'installation.backups', project: null, cardKey: null,
            cards: [], title: 'Backups', reason: value.stale ? 'Backups stale.' : 'Backups off.',
            observedAt: value.generatedAt, suggestedOperations: [],
          } : null);
        },
        error: () => {
          this.backupInFlight = false;
          this.recordRead('backups', false);
        },
      });
    }
    if (!this.inFlight) this.readFacts();
  }

  private readFacts(): void {
    this.inFlight = true;
    this.readOutdated = false;
    this.http.get<OperatorAttentionResponse>('/api/operator/attention').pipe(
      finalize(() => {
        this.inFlight = false;
        // A change during a poll needs one new read whether the poll succeeded or failed.
        if (this.readOutdated) this.readFacts();
      }),
    ).subscribe({
      next: response => {
        if (this.readOutdated) return;
        if (!Array.isArray(response?.items)) {
          this.recordRead('attention', false);
          return;
        }
        const items = response.items;
        this.recordRead('attention', true);
        if (!sameRows(this._facts(), items)) this._facts.set(items);
        if (this.readinessActive) void this.refreshReadiness();
      },
      error: (error: unknown) => {
        const denied = attentionReadDenied(error);
        if (denied) this._facts.set([]);
        if (denied || !this.readOutdated) this.recordRead('attention', false, denied);
      },
    });
  }

  private recordRead(source: ReadSource, success: boolean, denied = false): void {
    if (denied) this.reads[source].reset();
    if (success) this.reads[source].succeed();
    else this.reads[source].fail();
    this._denied.update(sources => {
      if (sources.has(source) === denied) return sources;
      const next = new Set(sources);
      if (denied) next.add(source);
      else next.delete(source);
      return next;
    });
  }

  private coverageOf(source: ReadSource): CoverageState {
    const read = this.reads[source];
    if (read.state() === 'not-loaded') return 'pending';
    if (read.state() === 'loaded') return 'current';
    if (this._denied().has(source)) return 'denied';
    return read.loadedAt() === null ? 'unavailable' : 'stale';
  }

  private async refreshReadiness(): Promise<void> {
    if (this.readinessInFlight) {
      this.readinessQueued = true;
      return;
    }
    this.readinessInFlight = true;
    const cards = this._facts().filter(item => item.type === 'human-review.ready'
      && (!item.project || !this._archivedProjects().has(item.project.toLowerCase()))
      && item.project && item.cardKey);
    const version = ++this.readinessVersion;
    this._readinessLoading.set(cards.length > 0);
    this._readinessError.set(false);
    if (cards.length === 0) {
      this._readiness.set(new Map());
      this._readinessChecked.set(true);
      this.readinessInFlight = false;
      return;
    }
    try {
      const found = new Map<string, AcceptanceReadinessItem>();
      // The endpoint caps named cards at 500 per request.
      for (let offset = 0; offset < cards.length; offset += 500) {
        const batch = cards.slice(offset, offset + 500);
        const report = await firstValueFrom(this.http.post<AcceptanceReadinessReport>(
          '/api/tasks/acceptance-readiness',
          { items: batch.map(item => ({ jobId: item.cardKey, project: item.project })) },
        ));
        for (const item of report.items) {
          found.set(readinessKey(item.projectName, item.taskKey || item.jobId), item);
          if (item.key) found.set(readinessKey(item.projectName, item.key), item);
        }
      }
      if (version !== this.readinessVersion || !this.readinessActive) return;
      this._readiness.set(found);
      this._readinessChecked.set(true);
    } catch {
      if (version !== this.readinessVersion || !this.readinessActive) return;
      this._readiness.set(new Map());
      this._readinessError.set(true);
      this._readinessChecked.set(false);
    } finally {
      if (version === this.readinessVersion) this._readinessLoading.set(false);
      this.readinessInFlight = false;
      if (this.readinessQueued && this.readinessActive) {
        this.readinessQueued = false;
        void this.refreshReadiness();
      }
    }
  }
}

function readinessKey(project: string, card: string): string {
  return `${project}\u0000${card}`;
}

function sameRows(current: readonly OperatorAttentionItem[], next: readonly OperatorAttentionItem[]): boolean {
  return current.length === next.length
    && current.every((item, index) => JSON.stringify(item) === JSON.stringify(next[index]));
}

export function attentionReadDenied(error: unknown): boolean {
  return error instanceof HttpErrorResponse && (error.status === 401 || error.status === 403);
}
