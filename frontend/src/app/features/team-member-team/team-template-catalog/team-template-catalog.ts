import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { Observable } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { editorMemberMessage, TEAM_RELATIONS, TEAM_RIGHTS, type RelationKind, type RightMode } from '../team-editor.model';
import { TeamTemplateApi } from '../../../services/team-template-api';
import { templateLabel, templatePath, versionKey, type TemplateCatalog, type TemplateChange, type TemplateEntry } from '../../../models/team-template.model';
import { templateFigureSummary } from '../team-evaluation.model';

@Component({
  selector: 'app-team-template-catalog',
  imports: [AppTooltipDirective, LoadingSurfaceComponent, PendingButtonDirective, OwnerStepUpComponent, StatusIndicatorComponent],
  templateUrl: './team-template-catalog.html',
  styleUrl: './team-template-catalog.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamTemplateCatalogComponent {
  private readonly http = inject(HttpClient);
  private readonly templates = inject(TeamTemplateApi);
  private readonly destroyRef = inject(DestroyRef);
  readonly workspaceId = input.required<string>();
  readonly workspaceName = input.required<string>();
  readonly back = output<void>();
  readonly openTeam = output<string | null>();

  protected readonly catalog = signal<TemplateCatalog | null>(null);
  protected readonly selectedKey = signal('');
  protected readonly destination = signal('');
  protected readonly comparison = signal('');
  protected readonly changes = signal<TemplateChange[] | null>(null);
  protected readonly busy = signal<'load' | 'place' | 'compare' | null>('load');
  protected readonly error = signal('');
  protected readonly verification = signal<StepUpTarget | null>(null);
  protected readonly published = signal<{ projectId: string | null; label: string; version: string } | null>(null);
  private readonly endpoint = computed(() => templatePath(this.workspaceId()));
  private readonly reloads = signal(0);
  private placementId = crypto.randomUUID();

  protected readonly selected = computed(() => this.catalog()?.templates.find(entry => versionKey(entry) === this.selectedKey()));
  protected readonly destinations = computed(() => this.catalog()?.places.filter(place => !place.version) ?? []);
  protected readonly publishedTeams = computed(() => this.catalog()?.places.filter(place => !!place.version) ?? []);
  protected readonly alternatives = computed(() => this.catalog()?.templates.filter(entry => versionKey(entry) !== this.selectedKey()) ?? []);
  protected readonly comparisonVersion = computed(() => this.alternatives().find(entry => versionKey(entry) === this.comparison()));
  protected readonly comparisonPlace = computed(() => this.publishedTeams()
    .find(place => 'place:' + (place.projectId ?? '') === this.comparison()));
  protected readonly comparisonLabel = computed(() => {
    const version = this.comparisonVersion();
    return version ? templateLabel(version) : this.comparisonPlace()?.name ?? '';
  });
  protected readonly versionKey = versionKey;
  protected readonly templateLabel = templateLabel;
  protected readonly figureSummary = templateFigureSummary;

  constructor() {
    effect(onCleanup => {
      const workspaceId = this.workspaceId();
      this.reloads();
      this.busy.set('load');
      const request = this.templates.list(workspaceId).subscribe({
        next: result => {
          this.catalog.set(result);
          if (!result.templates.some(entry => versionKey(entry) === this.selectedKey())) {
            this.selectedKey.set(result.templates[0] ? versionKey(result.templates[0]) : '');
          }
          this.busy.set(null);
        },
        error: failure => {
          this.error.set(editorMemberMessage(failure, 'The template catalog could not be loaded.'));
          this.busy.set(null);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void {
    this.error.set('');
    this.reloads.update(count => count + 1);
  }

  protected select(entry: TemplateEntry): void {
    this.selectedKey.set(versionKey(entry));
    this.chooseDestination('');
    this.chooseComparison('');
  }

  protected chooseDestination(value: string): void {
    this.destination.set(value);
    this.placementId = crypto.randomUUID();
    this.published.set(null);
    this.verification.set(null);
    this.error.set('');
  }

  protected chooseComparison(value: string): void {
    this.comparison.set(value);
    this.changes.set(null);
  }

  protected place(): void {
    const entry = this.selected();
    const place = this.destinations().find(candidate => (candidate.projectId ?? 'workspace') === this.destination());
    if (!entry || !place || this.busy()) return;
    this.request('place', this.templates.place(this.workspaceId(), entry.template, place.projectId, this.placementId), publication => {
      this.verification.set(null);
      this.destination.set('');
      this.published.set({ projectId: place.projectId, label: place.name, version: publication.version });
      this.reload();
    });
  }

  protected compare(): void {
    const entry = this.selected();
    if (!entry || !this.comparison() || this.busy()) return;
    const after = this.comparisonVersion()?.template ?? null;
    const place = this.comparisonPlace();
    if (!after && !place) return;
    this.request('compare', this.http.post<TemplateChange[]>(this.endpoint() + '/compare', {
      before: entry.template, after, place: place ? { workspaceId: this.workspaceId(), projectId: place.projectId } : null,
    }), changes => this.changes.set(changes));
  }

  protected changeValue(category: TemplateChange['category'], value: string | null): string {
    if (!value) return '';
    if (category === 'Right') return TEAM_RIGHTS[value as RightMode] ?? value;
    if (category === 'Relation') {
      const [kind, ...details] = value.split(' · ');
      return [TEAM_RELATIONS[kind as RelationKind]?.label ?? kind, ...details].join(' · ');
    }
    return value;
  }

  private request<T>(action: 'place' | 'compare', request: Observable<T>, complete: (result: T) => void): void {
    this.busy.set(action);
    this.error.set('');
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        this.busy.set(null);
        complete(result);
      },
      error: failure => {
        this.busy.set(null);
        if (action === 'place') {
          const place = this.destinations().find(candidate => (candidate.projectId ?? 'workspace') === this.destination());
          this.verification.set(refusedStepUp(failure, STEP_UP_ACTIONS.teamMemberChange,
            `You confirm: place the team ${this.selected()?.name ?? 'template'} in ${place?.name ?? 'the chosen place'}.`));
        }
        const issues: { message: string; severity: string }[] | undefined = failure.error?.issues;
        this.error.set(issues?.find(issue => issue.severity === 'error')?.message ??
          editorMemberMessage(failure, action === 'place' ? 'The team could not be placed.' : 'The comparison could not be loaded.'));
      },
    });
  }
}
