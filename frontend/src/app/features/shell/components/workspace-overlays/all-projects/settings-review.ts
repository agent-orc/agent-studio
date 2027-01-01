import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../../models/step-up.model';
import { refusedStepUp, stepUpMessage } from '../../../../../services/step-up-error';
import type { Batch, Plan, Snapshot, Standard, Value } from './catalogue';
import { changeLabel, changeSummary, speechIds } from './standard-rows';

type Patch = Record<string, Value>;
interface Proposal {
  changes: Patch;
  projectName?: string;
  revert?: string;
}

const root = '/api/settings';

@Injectable()
export class SettingsReview {
  private readonly http = inject(HttpClient);
  readonly snapshot = signal<Snapshot<Standard> | null>(null);
  readonly history = signal<Batch[]>([]);
  readonly reverted = computed(() => new Set(this.history().map(batch => batch.reverts)));
  readonly draft = signal<Patch>({});
  readonly project = signal<{ name: string; id: string } | null>(null);
  readonly plan = signal<Plan | null>(null);
  readonly proposal = signal<Proposal | null>(null);
  readonly busy = signal(false);
  readonly previewing = signal<string | null>(null);
  readonly error = signal('');
  readonly message = signal('');
  readonly verification = signal<StepUpTarget | null>(null);
  readonly byId = computed(() => new Map(this.snapshot()?.settings.map(row => [row.id, row])));
  readonly changedRows = computed(() => {
    const ids = new Set(this.edits());
    if (ids.has(speechIds[1])) {
      ids.delete(speechIds[1]);
      ids.add(speechIds[0]);
    }
    return ids.size;
  });
  readonly edits = computed(() => Object.keys(this.draft()));
  readonly affected = computed(() => new Set(this.plan()?.changes.flatMap(change => change.projects.map(p => p.project))).size);
  readonly drafts = computed(() => this.edits().map(id => {
    const row = this.byId().get(id)!;
    const project = this.project()?.name;
    const before = this.saved(row);
    const next = this.draft()[id];
    return { id, ...changeSummary(id, before, next), before, next,
      following: project ? 1 : row.following, kept: project ? 0 : row.own.length };
  }));
  readonly impacts = computed(() => this.plan()?.changes.map(change => {
    const row = this.byId().get(change.id)!;
    const { projectName, changes } = this.proposal()!;
    const impact = change.projects[0];
    const old = projectName ? row.own.find(item => item.project.toLowerCase() === projectName.toLowerCase())?.value : row.standard;
    const requested = changes[row.id];
    const next = requested === undefined ? impact?.newValue ?? row.standard
      : requested ?? (projectName ? null : row.builtIn);
    const affected = new Set(change.projects.map(item => item.project));
    return {
      ...change, label: changeLabel(row.id, old, next), old,
      next,
      kept: projectName ? [] : row.own.filter(item => !affected.has(item.project)),
    };
  }) ?? []);

  private pendingPage: boolean | undefined;

  private async request(operation: () => Promise<void>): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    this.message.set('');
    try {
      await operation();
    } catch (failure) {
      this.report(failure);
    } finally {
      this.previewing.set(null);
      this.busy.set(false);
      if (this.pendingPage !== undefined) {
        const history = this.pendingPage;
        this.pendingPage = undefined;
        this.reset();
        await this.load(history);
      }
    }
  }

  private report(failure: unknown): void {
    const target = refusedStepUp(failure, STEP_UP_ACTIONS.greenDeployReleaseSet,
      'Confirm the changes to release after a green deploy shown in this preview.');
    this.verification.set(target);
    if (target) return;
    const response = failure instanceof HttpErrorResponse ? failure : null;
    const fallback = response?.status === 403 ? 'Settings access is required. Ask the Owner to save these changes.'
      : response?.error?.error ?? 'Could not complete the request. Try again.';
    this.error.set(stepUpMessage(failure, fallback));
  }

  private async read(history: boolean): Promise<void> {
    const snapshot = await firstValueFrom(this.http.get<Snapshot<Standard>>(root + '/standards'));
    if (!Array.isArray(snapshot?.settings)) throw new Error('Invalid settings response.');
    if (history) {
      const feed = await firstValueFrom(this.http.get<Snapshot<Batch>>(root + '/changes'));
      if (!Array.isArray(feed?.settings)) throw new Error('Invalid settings history.');
      this.history.set(feed.settings);
    }
    this.snapshot.set(snapshot);
  }

  load(history: boolean): Promise<void> {
    if (this.busy()) {
      // Navigation can finish before a previous preview or save returns.
      this.pendingPage = history;
      return Promise.resolve();
    }
    this.snapshot.set(null);
    return this.request(() => this.read(history));
  }

  targets(id: string): Standard[] {
    const ids = speechIds.includes(id) ? speechIds : [id];
    return ids.flatMap(key => this.byId().get(key) ?? []);
  }

  saved(row: Standard): Value {
    const project = this.project()?.name.toLowerCase();
    return row.own.find(item => item.project.toLowerCase() === project)?.value ?? row.standard;
  }

  current(row: Standard): Value {
    return this.draft()[row.id] ?? this.saved(row);
  }

  edit(row: Standard, value: Value): void {
    const draft = { ...this.draft() };
    const project = this.project()?.name;
    const current = project ? row.own.find(item => item.project.toLowerCase() === project.toLowerCase())?.value : row.standard;
    if (JSON.stringify(value) === JSON.stringify(current)) delete draft[row.id];
    else draft[row.id] = value;
    this.draft.set(draft);
    this.error.set('');
    this.message.set('');
  }

  reset(): void {
    this.draft.set({});
    this.error.set('');
    this.message.set('');
    this.closePreview();
  }

  closePreview(): void {
    this.verification.set(null);
    this.plan.set(null);
    this.proposal.set(null);
    this.error.set('');
  }

  preview(batch?: Batch): Promise<void> {
    const proposal = batch ? {
      changes: Object.fromEntries(batch.changes.map(edit => [edit.id, edit.oldValue ?? null])),
      projectName: batch.project ?? undefined, revert: batch.id,
    } : { changes: this.draft(), projectName: this.project()?.name };
    return this.request(() => {
      this.previewing.set(batch?.id ?? 'draft');
      return this.inspect(proposal);
    });
  }

  suggest(id: string, changes: Patch, projectName?: string): Promise<void> {
    return this.request(() => {
      this.previewing.set(id);
      return this.inspect({ changes, projectName });
    });
  }

  private async inspect(proposal: Proposal): Promise<void> {
    const { changes, projectName } = proposal;
    const result = await firstValueFrom(this.http.post<Plan>(root + '/preview', { changes, projectName }));
    if (result.version !== this.snapshot()?.version) {
      await this.refreshPreview(proposal);
      return;
    }
    this.proposal.set(proposal);
    this.plan.set(result);
  }

  private async refreshPreview(proposal: Proposal): Promise<void> {
    this.closePreview();
    await this.read(!!proposal.revert);
    const { changes, projectName } = proposal;
    const plan = await firstValueFrom(this.http.post<Plan>(root + '/preview', { changes, projectName }));
    if (this.snapshot()?.version !== plan.version) {
      this.error.set('Settings changed again. Preview your changes again.');
      return;
    }
    this.proposal.set(proposal);
    this.plan.set(plan);
    this.message.set('Someone else saved settings. Review the updated preview before saving.');
  }

  save(): Promise<void> {
    return this.request(async () => {
      const proposal = this.proposal()!;
      const { projectName, changes, revert } = proposal;
      const version = this.plan()!.version;
      const url = projectName ? '/api/projects/' + encodeURIComponent(projectName) + '/settings/own' : root + '/standards';
      const write = revert
        ? this.http.post<Plan>(root + '/changes/' + revert + '/revert', { version })
        : this.http.put<Plan>(url, { changes, version });
      try {
        const result = await firstValueFrom(write);
        if (!result.saved) {
          this.error.set('Studio could not save the changes.');
          return;
        }
      } catch (failure) {
        if (failure instanceof HttpErrorResponse && failure.status === 409) {
          await this.refreshPreview(proposal);
          return;
        }
        throw failure;
      }
      this.reset();
      this.message.set('Changes saved.');
      this.snapshot.set(null);
      await this.read(!!revert);
    });
  }
}
