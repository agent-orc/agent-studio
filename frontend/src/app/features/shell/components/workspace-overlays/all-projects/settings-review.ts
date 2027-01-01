import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../../models/step-up.model';
import { refusedStepUp, stepUpMessage } from '../../../../../services/step-up-error';
import type { Batch, Plan, Snapshot, Standard, Value } from './catalogue';
import { changeGroups, changeLabel, changeSummary, formatted, speechIds, speechValue, transition } from './standard-rows';

type Patch = Record<string, Value>;
type PlanChange = Plan['changes'][number];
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
  readonly changedRows = computed(() => changeGroups(this.edits()).length);
  readonly edits = computed(() => Object.keys(this.draft()));
  readonly affected = computed(() => new Set(this.plan()?.changes.flatMap(change => change.projects.map(p => p.project))).size);
  readonly drafts = computed(() => changeGroups(this.edits()).map(ids => {
    const [id] = ids;
    const rows = ids.map(key => this.byId().get(key)!);
    const before = this.saved(rows[0]);
    const next = this.draft()[id];
    const text = speechIds.includes(id) ? this.speech(row => this.saved(row)) + ' → ' + this.speech(row => this.current(row))
      : transition(id, before, next);
    const owners = rows.map(row => row.own.map(item => item.project));
    // A project is out of reach only when it sets every value of this change itself.
    const unreached = owners[0].filter(name => owners.every(list => list.includes(name))).length;
    const project = this.project();
    return { id, ids, ...changeSummary(id, before, next), next, text,
      following: project ? 1 : rows[0].following + owners[0].length - unreached,
      kept: project ? 0 : new Set(owners.flat()).size };
  }));
  readonly impacts = computed(() => {
    const changes = this.plan()?.changes ?? [];
    return changeGroups(changes.map(change => change.id)).map(ids => {
      const group = changes.filter(change => ids.includes(change.id));
      return speechIds.includes(ids[0]) ? this.speechImpact(group) : this.impact(group[0]);
    });
  });

  private speech(read: (row: Standard) => Value | undefined): string {
    return speechValue(this.targets(speechIds[0]).map(read));
  }

  private own(row: Standard, project: string | undefined): Value | undefined {
    return row.own.find(item => item.project.toLowerCase() === project?.toLowerCase())?.value;
  }

  private bounds(change: PlanChange) {
    const row = this.byId().get(change.id)!;
    const { projectName, changes } = this.proposal()!;
    const requested = changes[row.id];
    const affected = new Set(change.projects.map(item => item.project));
    return {
      old: projectName ? this.own(row, projectName) : row.standard,
      next: requested === undefined ? change.projects[0]?.newValue ?? row.standard
        : requested ?? (projectName ? null : row.builtIn),
      kept: projectName ? [] : row.own.filter(item => !affected.has(item.project)),
    };
  }

  private impact(change: PlanChange) {
    const { id } = change;
    const { old, next, kept } = this.bounds(change);
    return {
      id, label: changeLabel(id, old, next), text: transition(id, old, next),
      projects: change.projects.map(({ project, oldValue, newValue }) => ({
        project, now: formatted(id, oldValue, newValue), after: formatted(id, newValue, oldValue),
      })),
      kept: kept.map(({ project, value }) => ({ project, value: formatted(id, value, old, next) })),
    };
  }

  private speechImpact(group: PlanChange[]) {
    const scope = this.proposal()!.projectName;
    const bounds = new Map(group.map(change => [change.id, this.bounds(change)]));
    const effective = (row: Standard, project?: string) => this.own(row, project) ?? row.standard;
    const entry = (row: Standard, project: string) =>
      group.find(change => change.id === row.id)?.projects.find(item => item.project === project);
    const after = (project: string) => this.speech(row => entry(row, project)?.newValue ?? effective(row, project));
    const names = (lists: { project: string }[][]) => Array.from(new Set(lists.flat().map(item => item.project)));
    return {
      id: speechIds[0], label: changeLabel(speechIds[0], undefined, undefined),
      text: this.speech(row => effective(row, scope)) + ' → ' + this.speech(row => {
        const change = bounds.get(row.id);
        return change ? change.next : effective(row, scope);
      }),
      projects: names(group.map(change => change.projects)).map(project => ({
        project, now: this.speech(row => entry(row, project)?.oldValue ?? effective(row, project)), after: after(project),
      })),
      kept: names(Array.from(bounds.values(), item => item.kept)).map(project => ({ project, value: after(project) })),
    };
  }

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
