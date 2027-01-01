import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, ElementRef, inject, input, output, signal, viewChild } from '@angular/core';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../models/step-up.model';
import { refusedStepUp } from '../../../services/step-up-error';
import { templateLabel, versionKey, type TemplateEntry, type TemplateVersion } from '../../../models/team-template.model';
import { TeamTemplateApi } from '../../../services/team-template-api';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { Observable } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TeamEditorAddComponent } from '../team-editor-add/team-editor-add';
import { TeamEditorCanvasComponent } from '../team-editor-canvas/team-editor-canvas';
import { TeamEditorMemberComponent } from '../team-editor-member/team-editor-member';
import { TeamEditorNamingComponent } from '../team-editor-naming/team-editor-naming';
import { VersionHistoryComponent } from '../../decision-records/version-history/version-history.component';
import { ChangePreviewComponent } from '../../change-impact/change-preview/change-preview.component';
import { changePreviewHeaders, type ChangePreviewRequest } from '../../change-impact/change-impact.model';
import { acceptanceAuthorityChanges, CARD_ACCEPTANCE, withAcceptance, type AcceptanceChange } from '../team-acceptance.model';
import { editorMemberMessage, editorPath, holdsRight, withNamingStrategy, type NamingStrategyValue, type RelationDraft, type RightMode, type TeamCheck, type TeamDefinition,
  type TeamEditorMember, type TeamEditorState, type TeamIssue, type TeamPublication, type TeamRelation, type TeamScope,
  type TemplatePreview } from '../team-editor.model';

const NO_ISSUES: readonly TeamIssue[] = [];
const DESIGN_RIGHTS = ['design.rule.change', 'design.review.ui'] as const;

@Component({
  selector: 'app-team-editor',
  imports: [AppTooltipDirective, LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent, TeamEditorAddComponent, VersionHistoryComponent,
    TeamEditorCanvasComponent, TeamEditorMemberComponent, TeamEditorNamingComponent, OwnerStepUpComponent, ChangePreviewComponent],
  templateUrl: './team-editor.html',
  styleUrl: './team-editor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorComponent {
  private readonly http = inject(HttpClient);
  private readonly templateApi = inject(TeamTemplateApi);
  private readonly destroyRef = inject(DestroyRef);
  readonly scope = input.required<TeamScope>();
  readonly scopeLabel = input.required<string>();
  readonly back = output<void>();
  private readonly endpoint = computed(() => editorPath(this.scope()));
  /** AGT-4976: the team id of the version set: the workspace, or `workspace:project`. */
  protected readonly teamId = computed(() => {
    const scope = this.scope();
    return scope.projectId ? `${scope.workspaceId}:${scope.projectId}` : scope.workspaceId;
  });

  private readonly inspector = viewChild<ElementRef<HTMLElement>>('inspector');
  protected readonly loaded = signal<TeamEditorState | null>(null);
  protected readonly definition = signal<TeamDefinition | null>(null);
  protected readonly selectedId = signal<string | null>(null);
  protected readonly connection = signal<RelationDraft | null>(null);
  protected readonly adding = signal(false);
  protected readonly hiringNotice = signal('');
  protected readonly busy = signal<'load' | 'check' | 'publish' | 'templates' | 'save-template' | 'load-template' | null>('load');
  private readonly reloadCount = signal(0);
  protected readonly error = signal('');
  protected readonly stale = signal(false);
  protected readonly result = signal<TeamCheck | null>(null);
  protected readonly published = signal(false);
  protected readonly templatePanel = signal<'save' | 'load' | null>(null);
  protected readonly templateName = signal('');
  protected readonly templateNotice = signal('');
  protected readonly templates = signal<TemplateEntry[]>([]);
  protected readonly templateChoice = signal('');
  protected readonly templateLabel = templateLabel;
  protected readonly versionKey = versionKey;
  protected readonly verification = signal<StepUpTarget | null>(null);
  /** AGT-4977: the draft's consequences, shown before it is published. */
  protected readonly publishPreview = signal<ChangePreviewRequest | null>(null);
  private readonly templateDraft = signal<{ template: TemplateVersion; preview: TemplatePreview } | null>(null);
  private selectAfterLoad: string | null = null;
  private saveId = crypto.randomUUID();

  protected readonly dirty = computed(() =>
    !!this.templateDraft() || JSON.stringify(this.definition()) !== JSON.stringify(this.loaded()?.definition));
  protected readonly errors = computed(() => this.result()?.issues.filter(issue => issue.severity === 'error').length ?? 0);
  protected readonly warnings = computed(() => this.result()?.issues.filter(issue => issue.severity === 'warning').length ?? 0);
  protected readonly issueRows = computed(() => {
    const occurrences = new Map<string, number>();
    return (this.result()?.issues ?? []).map(issue => {
      const identity = JSON.stringify([issue.severity, issue.code, issue.memberIds, issue.message]);
      const ordinal = occurrences.get(identity) ?? 0;
      occurrences.set(identity, ordinal + 1);
      return { issue, key: identity + ':' + ordinal };
    });
  });
  protected readonly availableMembers = computed(() =>
    [...(this.loaded()?.members ?? []), ...(this.templateDraft()?.preview.members ?? [])]);
  protected readonly members = computed(() => new Map(this.availableMembers().map(member => [member.id, member])));
  protected readonly restrictedRights = computed(() => {
    const counts = new Map<string, number>();
    const holders = new Map<string, string>();
    for (const [id, member] of this.members()) {
      for (const handle of [member.handle, ...member.previousHandles]) holders.set(handle, id);
    }
    for (const right of this.definition()?.rights ?? []) {
      const id = holders.get(right.holder);
      if (id && right.right !== 'alone') counts.set(id, (counts.get(id) ?? 0) + 1);
    }
    return counts;
  });
  protected readonly memberIssues = computed(() => {
    const issues = new Map<string, TeamIssue[]>();
    for (const issue of this.result()?.issues ?? []) {
      for (const id of new Set(issue.memberIds)) {
        const rows = issues.get(id) ?? [];
        rows.push(issue);
        issues.set(id, rows);
      }
    }
    for (const rows of issues.values()) rows.sort((a, b) => a.severity.localeCompare(b.severity));
    return issues;
  });
  protected readonly selected = computed(() => {
    const id = this.selectedId();
    if (!id) return null;
    return this.members().get(id) ?? {
      id, name: id, handle: '', previousHandles: [], roleId: '', role: 'Unavailable team member',
      revision: '', state: '', place: null, grantable: [],
    };
  });
  protected readonly selectedIssues = computed(() => this.memberIssues().get(this.selectedId() ?? '') ?? NO_ISSUES);
  protected readonly canPublish = computed(() =>
    (this.dirty() || this.loaded()?.version === null) && !!this.result() && !this.errors() && !this.busy() && !this.stale() && !this.adding() && !this.connection());

  constructor() {
    effect(onCleanup => {
      const endpoint = this.endpoint();
      this.reloadCount();
      this.loaded.set(null);
      this.definition.set(null);
      this.templateDraft.set(null);
      this.templatePanel.set(null);
      this.select(null);
      this.invalidateCheck();
      this.stale.set(false);
      this.busy.set('load');
      const request = this.http.post<TeamEditorState>(endpoint + '/load', null).subscribe({
        next: state => {
          this.loaded.set(state);
          this.definition.set(state.definition);
          this.select(this.selectAfterLoad ?? state.definition.members[0] ?? null);
          this.selectAfterLoad = null;
          this.busy.set(null);
        },
        error: failure => {
          this.error.set(editorMemberMessage(failure, 'The team could not be loaded.'));
          this.busy.set(null);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void { this.reloadCount.update(value => value + 1); }

  protected discard(): void {
    const definition = this.loaded()?.definition;
    if (!definition || this.busy()) return;
    this.definition.set(definition);
    this.templateDraft.set(null);
    this.select(definition.members[0] ?? null);
    this.invalidateCheck();
  }

  protected select(id: string | null): void {
    this.selectedId.set(id);
    this.connection.set(null);
    this.adding.set(false);
  }

  protected selectFromStructure(id: string): void {
    if (this.adding()) return;
    this.select(id);
    if (window.matchMedia('(width < 600px)').matches) {
      const inspector = this.inspector()?.nativeElement;
      inspector?.focus({ preventScroll: true });
      inspector?.scrollIntoView({ block: 'start' });
    }
  }

  protected openAdd(): void {
    this.hiringNotice.set('');
    this.connection.set(null);
    this.adding.set(true);
  }

  protected startConnection(connection: RelationDraft): void {
    if (this.busy() || this.adding()) return;
    this.select(connection.from);
    this.connection.set(connection);
  }

  protected add(member: TeamEditorMember): void {
    const definition = this.definition();
    if (!definition || definition.members.includes(member.id)) return;
    this.edit({ ...definition, members: [...definition.members, member.id] });
    this.select(member.id);
  }

  protected hired({ member, goal, team }: { member: TeamEditorMember; goal: string | null; team: TeamEditorState }): void {
    this.loaded.set(team);
    this.edit(team.definition);
    this.select(member.id);
    this.hiringNotice.set(`${member.name} started in Shadow. ${goal ? 'Draft goal ' + goal + ' is ready for review.' : 'The appointment includes a draft goal.'}`);
  }

  protected reviewed(member: TeamEditorMember): void {
    this.selectAfterLoad = member.id;
    this.reload();
    this.hiringNotice.set(`${member.name} · ${member.state === 'active' ? 'Kept' : member.state === 'retired' ? 'Retired' : 'Shadow restarted'}`);
  }

  protected remove(member: TeamEditorMember): void {
    const definition = this.definition();
    if (!definition) return;
    const members = definition.members.filter(id => id !== member.id);
    this.edit({
      ...definition, members,
      relations: definition.relations.filter(relation => relation.from !== member.id
        && (relation.to !== member.id || relation.targetTeam === 'workspace')),
      rights: definition.rights.filter(right => !holdsRight(member, right)),
    });
    this.select(members[0] ?? null);
  }

  protected saveRelation(link: RelationDraft): void {
    const definition = this.definition();
    if (!definition || !link.kind || !link.to) return;
    const relation: TeamRelation = { kind: link.kind, from: link.from, to: link.to,
      targetTeam: link.targetTeam ?? null, what: link.what ?? null, when: link.when?.trim() || null };
    const relations = [...definition.relations];
    if (link.index === undefined) relations.push(relation);
    else relations[link.index] = relation;
    this.edit({ ...definition, relations });
    this.connection.set(null);
  }

  protected removeRelation(index: number): void {
    const definition = this.definition();
    if (definition) this.edit({ ...definition, relations: definition.relations.filter((_, position) => position !== index) });
  }

  protected changeRight(member: TeamEditorMember, kind: string, right: RightMode | null): void {
    const definition = this.definition();
    const team = this.loaded()?.scope;
    if (!definition || !team || !member.handle) return;
    const rights = definition.rights.filter(entry => entry.decisionKind !== kind || !holdsRight(member, entry));
    if (right) rights.push({ holder: member.handle, decisionKind: kind, right, team });
    this.edit({ ...definition, rights });
  }

  /** Edits the right in place, so its holder handle and other fields stay as published. */
  protected changeAcceptance(member: TeamEditorMember, change: AcceptanceChange): void {
    const definition = this.definition();
    if (!definition) return;
    this.edit({ ...definition, rights: definition.rights.map(right =>
      right.decisionKind === CARD_ACCEPTANCE && holdsRight(member, right) ? withAcceptance(right, change) : right) });
  }

  protected canAddDesignRights(issue: TeamIssue): boolean {
    const member = this.members().get(issue.memberIds[0]);
    return !!member?.handle && DESIGN_RIGHTS.every(kind => member.grantable.includes(kind));
  }

  protected addDesignRights(issue: TeamIssue): void {
    const definition = this.definition();
    const team = this.loaded()?.scope;
    const id = issue.memberIds[0];
    const member = this.members().get(id);
    if (!definition || !team || !member || !definition.members.includes(id)
      || !this.canAddDesignRights(issue) || this.busy() || this.adding() || this.connection()
      || definition.rights.some(right => DESIGN_RIGHTS.some(kind => right.decisionKind === kind))) return;
    const quality = definition.members.find(from => this.members().get(from)?.roleId === 'quality-lead'
      && !definition.relations.some(relation => relation.kind === 'decides-disputes-of'
        && relation.from === from && relation.to === id));
    const relations = [...definition.relations];
    if (quality && !relations.some(relation => relation.kind === 'second-opinion-for'
      && relation.from === quality && relation.to === id)) {
      relations.push({ kind: 'second-opinion-for', from: quality, to: id });
    }
    const rights = DESIGN_RIGHTS.map(decisionKind => ({ decisionKind, holder: member.handle, right: 'alone' as const, team }));
    this.edit({ ...definition, relations, rights: [...definition.rights, ...rights] });
    this.selectFromStructure(id);
  }

  protected showTemplates(panel: 'save' | 'load'): void {
    this.templatePanel.set(panel);
    this.templateChoice.set('');
    this.templateNotice.set('');
    this.error.set('');
    if (panel === 'load') {
      this.run('templates', this.templateApi.list(this.scope().workspaceId),
        result => this.templates.set(result.templates));
    }
  }

  protected nameTemplate(name: string): void {
    this.templateName.set(name);
    this.saveId = crypto.randomUUID();
  }

  protected saveTemplate(): void {
    const definition = this.definition();
    if (!definition || !this.templateName().trim() || this.busy()) return;
    const source = this.templateDraft();
    this.run('save-template', this.http.post<TemplateVersion>(this.endpoint() + '/templates/save', {
      name: this.templateName().trim(), saveId: this.saveId, definition,
      source: source?.template ?? null, planToken: source?.preview.planToken ?? null,
    }), result => {
      this.templateNotice.set(`Saved ${this.templateName().trim()} · v${result.version}.`);
      this.nameTemplate('');
      this.templatePanel.set(null);
    });
  }

  protected loadTemplate(): void {
    const entry = this.templates().find(candidate => versionKey(candidate) === this.templateChoice());
    if (!entry || this.busy()) return;
    this.run('load-template', this.http.post<TemplatePreview>(this.endpoint() + '/templates/load', entry.template), preview => {
      this.templateDraft.set({ template: entry.template, preview });
      this.edit(preview.definition);
      this.select(preview.definition.members[0] ?? null);
      this.templateNotice.set(`Loaded ${templateLabel(entry)} as a draft.`);
      this.templatePanel.set(null);
    });
  }

  protected check(): void {
    const draft = this.definition();
    if (!draft || this.busy()) return;
    const template = this.templateDraft();
    const payload = template ? { template: template.template, definition: draft, baseVersion: this.loaded()?.version,
      planToken: template.preview.planToken } : draft;
    this.run('check', this.http.post<TeamCheck>(this.endpoint() + (template ? '/templates/check' : '/check'), payload),
      check => this.result.set(check));
  }

  protected setWeeklyBudget(value: number): void {
    const definition = this.definition();
    if (definition) this.edit({ ...definition, weeklyBudgetUsd: Number.isFinite(value) ? value : null });
  }

  protected setNamingStrategy(value: NamingStrategyValue | null): void {
    const definition = this.definition();
    if (definition) this.edit(withNamingStrategy(definition, value));
  }

  /** AGT-4985: the publish preview notes that a new strategy only names members added later. */
  protected readonly namingChanged = computed(() =>
    JSON.stringify(this.definition()?.namingStrategy ?? null) !== JSON.stringify(this.loaded()?.definition.namingStrategy ?? null));

  /** AGT-5472: members the draft newly allows to accept or send back cards. */
  protected readonly authorityChanges = computed(() =>
    acceptanceAuthorityChanges(this.loaded()?.definition, this.definition(), this.members()));

  /** Publishing first shows who the draft affects and the team's weekly cost before and after. */
  protected reviewPublish(): void {
    const definition = this.definition();
    if (!definition || !this.canPublish()) return;
    this.publishPreview.set({ kind: 'team', id: this.teamId(),
      change: { action: 'publish', definition, ...(this.templateDraft() ? { templateDraft: true } : {}) } });
  }

  protected publish(previewId: string): void {
    const state = this.loaded();
    const definition = this.definition();
    if (!state || !definition || !this.canPublish()) return;
    const template = this.templateDraft();
    const draft = { definition, baseVersion: state.version };
    const payload = template ? { ...draft, template: template.template, planToken: template.preview.planToken } : draft;
    this.run('publish', this.http.post<TeamPublication>(this.endpoint() + (template ? '/templates/publish' : '/publish'), payload,
      { headers: changePreviewHeaders(previewId) }),
      result => {
        this.publishPreview.set(null);
        if (template) {
          this.templateNotice.set('Template draft published.');
          this.reload();
          return;
        }
        this.loaded.set({ ...state, version: result.version, definition });
        this.result.set(result);
        this.published.set(true);
      });
  }

  protected issueMessage(issue: TeamIssue): string {
    return issue.memberIds.reduce((message, id) => {
      const name = this.members().get(id)?.name;
      return name ? message.replaceAll(id, name) : message;
    }, issue.message);
  }

  private run<T>(action: NonNullable<ReturnType<typeof this.busy>>, request: Observable<T>, complete: (value: T) => void): void {
    const endpoint = this.endpoint();
    this.busy.set(action);
    this.error.set('');
    this.published.set(false);
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        if (endpoint !== this.endpoint()) return;
        this.busy.set(null);
        complete(result);
      },
      error: failure => {
        if (endpoint !== this.endpoint()) return;
        this.busy.set(null);
        if (failure instanceof HttpErrorResponse && failure.status === 422 && Array.isArray(failure.error?.issues)) {
          this.result.set(failure.error);
          return;
        }
        if (action === 'check') this.result.set(null);
        if (action === 'publish') {
          this.verification.set(refusedStepUp(failure, STEP_UP_ACTIONS.teamMemberChange, `You confirm: publish the team of ${this.scopeLabel()}.`));
        }
        if (failure instanceof HttpErrorResponse && failure.error?.error === 'team-version-changed') {
          this.stale.set(true);
        }
        const messages = {
          load: 'The team could not be loaded.',
          check: 'The draft could not be checked.',
          publish: 'The draft could not be published.',
          templates: 'The template catalog could not be loaded.',
          'save-template': 'The template could not be saved.',
          'load-template': 'The template draft could not be loaded.',
        };
        this.error.set(editorMemberMessage(failure, messages[action]));
      },
    });
  }

  private edit(definition: TeamDefinition): void {
    this.definition.set(definition);
    this.invalidateCheck();
  }

  private invalidateCheck(): void {
    // A changed draft is another publication, so a waiting confirmation is dropped.
    this.verification.set(null);
    this.publishPreview.set(null);
    this.result.set(null);
    this.published.set(false);
    this.error.set('');
  }
}
