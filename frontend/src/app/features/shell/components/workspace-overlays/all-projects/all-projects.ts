import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, effect, ElementRef, inject, input, signal, untracked, viewChild } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import { WorkspaceOverlaysService } from '../../../../../core/workspace/workspace-overlays.service';
import { studioProjectSlug } from '../../../../../core/navigation/studio-project-slug.util';
import { ProjectLookupService } from '../../../../../services/project-lookup.service';
import type { WatchPathEntry } from '../../../../../models/task.model';
import { containScrollKeys } from '../../../../../utils/contain-scroll-keys';
import { catalogue, columns, difference, display, groupStandards, type Batch, type Standard, type Value } from './catalogue';
import { SettingsReview } from './settings-review';

@Component({
  selector: 'app-all-projects',
  imports: [DatePipe, LoadingSurfaceComponent, PendingButtonDirective, SettingGroupComponent, SettingRowComponent,
    StatusIndicatorComponent, DisclosureMarkerComponent, TooltipDirective, OwnerStepUpComponent],
  providers: [SettingsReview],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './all-projects.html',
  styleUrl: './all-projects.scss',
})
export class AllProjectsComponent {
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly registry = inject(ProjectLookupService);
  readonly review = inject(SettingsReview);
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  private readonly body = viewChild<ElementRef<HTMLElement>>('settingsBody');
  readonly containScrollKeys = containScrollKeys;
  readonly section = this.overlays.section;
  readonly info = catalogue;
  readonly display = display;
  readonly difference = difference;
  readonly rejectedBatch = signal<string | null>(null);
  readonly batchError = computed(() => this.rejectedBatch() === null ? ''
    : 'Enter batch options as a JSON object with an enabled switch.');
  readonly json = (value: Value) => JSON.stringify(value, null, 2);
  readonly needsOwner = computed(() => this.review.plan()?.changes.some(change => change.ownerOnly));
  readonly needsFactor = computed(() => this.review.plan()?.changes.some(change => change.secondFactor));
  readonly expanded = signal('');
  readonly columns = computed(() => columns.flatMap(id => this.review.byId().get(id) ?? []));
  readonly groups = computed(() => groupStandards(this.review.snapshot()?.settings ?? []));
  readonly own = computed(() => {
    const index = new Map<string, Map<string, Value>>();
    for (const setting of this.review.byId().values()) {
      for (const entry of setting.own) {
        const key = entry.project.toLowerCase();
        if (!index.has(key)) index.set(key, new Map());
        index.get(key)!.set(setting.id, entry.value);
      }
    }
    return index;
  });
  readonly workspaces = computed(() => {
    const known = new Set<string>();
    const row = (name: string, id = name.toLowerCase()) => {
      const key = name.toLowerCase();
      known.add(key);
      const values = this.own().get(key) ?? new Map<string, Value>();
      return { id, name, values, fields: Array.from(values.keys()) };
    };
    const groups = this.registry.workspaceList().map(workspace => ({
      id: workspace.id, label: workspace.displayName,
      rows: workspace.projects.map(project => row(project.displayName, project.id)),
    })).filter(group => group.rows.length);
    const others = [...this.watchPaths().map(path => path.name),
      ...Array.from(this.review.byId().values()).flatMap(setting => setting.own.map(entry => entry.project))];
    const rows = others.flatMap(name => known.has(name.toLowerCase()) ? [] : [row(name)]);
    if (rows.length) groups.push({ id: 'unassigned', label: 'Other projects', rows });
    return groups;
  });
  readonly count = computed(() => this.workspaces().reduce((sum, group) => sum + group.rows.length, 0));
  readonly sectionTitle = computed(() => this.section() === 'standards' ? 'Standards'
    : this.section() === 'changes' ? 'Changes' : 'Overview');

  constructor() {
    effect(() => {
      if (this.review.error() || this.review.message()) {
        this.focusStart();
      }
    });
    effect(() => {
      const section = this.section();
      untracked(() => {
        const body = this.body();
        if (body) body.nativeElement.scrollTop = 0;
        this.expanded.set('');
        this.rejectedBatch.set(null);
        this.review.project.set(null);
        this.review.reset();
        void this.review.load(section === 'changes');
      });
    });
  }

  standards(): void {
    this.overlays.select('standards');
  }

  closeValue(): void {
    this.rejectedBatch.set(null);
    this.review.reset();
    this.review.project.set(null);
    this.focusStart();
  }

  current(row: Standard): Value {
    const draft = this.review.draft()[row.id];
    if (draft !== undefined) return draft;
    const project = this.review.project()?.name.toLowerCase();
    if (!project) return row.standard;
    return row.own.find(item => item.project.toLowerCase() === project)?.value ?? row.standard;
  }

  ownCount(count: number): string {
    return count + (count === 1 ? ' project sets its' : ' projects set their') + ' own value';
  }

  toggle(key: string): void {
    this.expanded.update(previous => previous === key ? '' : key);
  }

  openValue(name: string, id: string): void {
    this.discard();
    const entry = this.review.byId().get(id)?.own.find(item => item.project.toLowerCase() === name.toLowerCase());
    this.review.project.set({ name: entry?.project ?? name, id });
    this.focusStart();
  }

  projectHref(project: string): string {
    return '#/projects/' + studioProjectSlug(project) + '/settings';
  }

  change(row: Standard, text: string): void {
    if (row.type === 'boolean') this.review.edit(row, text === 'true');
    else if (row.type === 'integer') this.review.edit(row, text === '' ? '' : Number(text));
    else if (row.type === 'object') this.review.edit(row, { ...(this.current(row) as object), enabled: text === 'true' });
    else this.review.edit(row, text);
  }

  editBatch(row: Standard, text: string): void {
    try {
      const value = JSON.parse(text);
      if (value && typeof value === 'object' && typeof value.enabled === 'boolean') {
        this.review.edit(row, value);
        this.rejectedBatch.set(null);
        return;
      }
    } catch {
      // Keep the text in the editor until the complete object is valid.
    }
    this.rejectedBatch.set(text);
  }

  discard(): void {
    this.rejectedBatch.set(null);
    this.review.reset();
  }

  private focusStart(): void {
    const body = this.body()?.nativeElement;
    if (!body) return;
    body.scrollTop = 0;
    body.focus();
  }

  async preview(batch?: Batch): Promise<void> {
    await this.review.preview(batch);
    this.focusStart();
  }
}
