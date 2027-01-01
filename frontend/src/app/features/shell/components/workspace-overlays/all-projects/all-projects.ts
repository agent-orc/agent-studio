import { DatePipe } from '@angular/common';
import { afterRenderEffect, HostListener, ChangeDetectionStrategy, Component, computed, effect, ElementRef, inject, input, linkedSignal, output, signal, untracked, viewChild } from '@angular/core';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OwnerStepUpComponent } from '../../../../../components/owner-step-up/owner-step-up';
import { WorkspaceOverlaysService } from '../../../../../core/workspace/workspace-overlays.service';
import { studioProjectSlug } from '../../../../../core/navigation/studio-project-slug.util';
import { ProjectLookupService } from '../../../../../services/project-lookup.service';
import type { WatchPathEntry } from '../../../../../models/task.model';
import { containScrollKeys } from '../../../../../utils/contain-scroll-keys';
import { SettingsReview } from './settings-review';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { DialogComponent } from '@studio/ui/components/dialog/dialog.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { SECTION_LABELS, SETTINGS_GROUPS } from '../settings-navigation';
import { type Batch, type Value, difference, original } from './catalogue';
import { catalogue, changeLabel, formatted, groupStandards, readField } from './standard-rows';
import { projectIndex } from './projects';
import { ComparisonComponent } from './comparison/comparison';
import { StandardEditorComponent } from './standard-editor/standard-editor';

@Component({
  selector: 'app-all-projects',
  imports: [DatePipe, DisclosureMarkerComponent, LoadingSurfaceComponent, PendingButtonDirective, ComparisonComponent, StandardEditorComponent, DialogComponent, StudioIconComponent, SettingRowComponent,
    StatusIndicatorComponent, OwnerStepUpComponent],
  providers: [SettingsReview],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './all-projects.html',
  styleUrl: './all-projects.scss',
})
export class AllProjectsComponent {
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly registry = inject(ProjectLookupService);
  readonly review = inject(SettingsReview);
  readonly locations = input<readonly { id: string; label: string }[]>([]);
  readonly loadLocations = output<void>();
  readonly watchPaths = input<readonly WatchPathEntry[]>([]);
  private readonly body = viewChild<ElementRef<HTMLElement>>('settingsBody');
  readonly containScrollKeys = containScrollKeys;
  readonly section = this.overlays.section;
  readonly info = catalogue;
  readonly formatted = formatted;
  readonly changeLabel = changeLabel;
  readonly query = signal('');
  readonly expandedDrafts = linkedSignal<string[], Set<string>>({
    source: this.review.edits,
    computation: (ids, previous): Set<string> => new Set(ids.filter(id => previous?.value.has(id))),
  });

  toggleDraft(id: string): void {
    const open = new Set(this.expandedDrafts());
    if (open.has(id)) open.delete(id);
    else open.add(id);
    this.expandedDrafts.set(open);
  }

  readonly term = computed(() => this.query().trim().toLowerCase());
  readonly search = viewChild<ElementRef<HTMLInputElement>>('search');
  readonly editor = viewChild(StandardEditorComponent);
  private readonly jump = signal('');
  readonly searchResults = computed(() => {
    const term = this.term();
    if (!term) return [];
    return groupStandards(this.review.snapshot()?.settings ?? []).flatMap(group => group.items.flatMap(field => {
      const row = this.review.targets(field.id)[0];
      const former = this.review.targets(field.id).map(setting => original[setting.id]?.label)
        .find(label => label && label !== field.label && label.toLowerCase().includes(term));
      if (!former && ![field.label, field.hint].some(text => text.toLowerCase().includes(term))) return [];
      const standard = field.option ? formatted(field.key, readField(field, row.standard)) : formatted(field.id, row.standard);
      return [{ field, former, standard }];
    }));
  });
  readonly matchHeading = computed(() => {
    const count = this.searchResults().length + this.pages().length;
    if (!count) return 'No setting found';
    return count + (count === 1 ? ' setting' : ' settings') + ' for “' + this.query().trim() + '”';
  });
  readonly pages = computed(() => SETTINGS_GROUPS[1].sections.filter(key => SECTION_LABELS[key].toLowerCase().includes(this.term())));
  readonly labels = SECTION_LABELS;
  readonly own = computed(() => projectIndex(this.review.snapshot()?.settings ?? []));
  readonly projects = computed(() => {
    const known = new Set<string>();
    const row = (name: string, workspace: string, id = name.toLowerCase()) => {
      const key = name.toLowerCase();
      known.add(key);
      const values = this.own().get(key) ?? new Map<string, Value>();
      return { id, name, workspace, values };
    };
    const rows = this.registry.workspaceList().flatMap(workspace =>
      workspace.projects.map(project => row(project.displayName, workspace.displayName, project.id)));
    const others = [...this.watchPaths().map(path => path.name),
      ...Array.from(this.review.byId().values()).flatMap(setting => setting.own.map(entry => entry.project))];
    for (const name of others) {
      if (!known.has(name.toLowerCase())) rows.push(row(name, 'Other projects'));
    }
    return rows;
  });
  readonly different = computed(() => this.projects().filter(item => item.values.size > 0));
  readonly sectionTitle = computed(() => this.section() === 'standards' ? 'Standards'
    : this.section() === 'changes' ? 'Changes' : 'All projects');
  readonly needsOwner = computed(() => this.review.plan()?.changes.some(change => change.ownerOnly));
  readonly needsFactor = computed(() => this.review.plan()?.changes.some(change => change.secondFactor));
  readonly invalid = computed(() => this.review.drafts().some(draft => {
    const value = draft.next;
    if (value === '') return true;
    if (!value || typeof value !== 'object') return false;
    const maximum = Number(value['maximumSize']);
    const deadline = Number(value['deadlineMinutes']);
    return maximum < 1 || maximum > 8 || deadline < 1 || deadline > 1440;
  }));
  readonly names = computed(() => this.review.drafts().map(item => {
    const own = new Set(this.review.byId().get(item.id)?.own.map(value => value.project.toLowerCase()));
    const project = this.review.project();
    const projects = project ? [project.name] : this.projects().filter(row => !own.has(row.name.toLowerCase())).map(row => row.name);
    return { ...item, projects };
  }));

  constructor() {
    afterRenderEffect(() => {
      const key = this.jump();
      const editor = this.editor();
      if (!key || !editor || !this.review.snapshot()) return;
      const field = catalogue[key];
      if (!field) return;
      if (editor.expanded() !== key) {
        editor.open(field);
        return;
      }
      const target = this.body()?.nativeElement.querySelector<HTMLElement>('#row-' + key + ' button');
      if (target) {
        target.focus({ preventScroll: true });
        target.scrollIntoView?.({ block: 'center' });
        this.jump.set('');
      }
    });
    effect(() => {
      if ((this.review.error() || this.review.message()) && !this.review.plan()) {
        this.focusStart();
      }
    });
    effect(() => {
      const section = this.section();
      untracked(() => {
        const body = this.body();
        if (body) body.nativeElement.scrollTop = 0;
        this.query.set('');
        this.review.project.set(null);
        this.review.reset();
        void this.review.load(section === 'changes');
      });
    });
  }

  @HostListener('document:keydown', ['$event'])
  shortcut(event: KeyboardEvent): void {
    const target = event.target;
    if (!(target instanceof HTMLElement)) return;
    if (event.defaultPrevented || event.key !== '/' || event.ctrlKey || event.metaKey || event.altKey || this.review.plan() ||
        target.isContentEditable || target.closest('input, textarea, select, [role="textbox"], [role="dialog"]')) return;
    event.preventDefault();
    this.search()?.nativeElement.focus();
  }

  find(text: string): void {
    this.query.set(text);
    const body = this.body()?.nativeElement;
    if (body) body.scrollTop = 0;
  }

  navigate(key: string): void {
    this.find('');
    const project = this.review.project();
    if (project && this.review.edits().length && project.id === key) {
      this.jump.set(catalogue[project.id].key);
      return;
    }
    if (project) this.review.reset();
    this.review.project.set(null);
    this.jump.set(key);
    this.overlays.select('standards');
    if (!key) this.focusStart();
  }

  selectPage(key: keyof typeof SECTION_LABELS): void {
    this.find('');
    this.overlays.select(key);
  }

  cancel(): void {
    if (!this.review.busy()) this.review.closePreview();
  }

  fieldKey(id: string): string {
    return catalogue[id].key;
  }

  historyValue(id: string, before?: Value, after?: Value): string {
    return id === 'batchGate' ? difference(before, after) : formatted(id, before) + ' → ' + formatted(id, after);
  }

  closeValue(): void {
    this.review.reset();
    this.review.project.set(null);
    this.focusStart();
  }

  openValue(name: string, id: string): void {
    this.review.reset();
    const entry = this.review.byId().get(id)?.own.find(item => item.project.toLowerCase() === name.toLowerCase());
    this.review.project.set({ name: entry?.project ?? name, id });
    this.focusStart();
  }

  projectHref(project: string): string {
    return '#/projects/' + studioProjectSlug(project) + '/settings';
  }

  private focusStart(): void {
    const body = this.body()?.nativeElement;
    if (!body) return;
    body.scrollTop = 0;
    body.focus();
  }

  async preview(batch?: Batch): Promise<void> {
    await this.review.preview(batch);
    if (!this.review.plan()) this.focusStart();
  }
}
