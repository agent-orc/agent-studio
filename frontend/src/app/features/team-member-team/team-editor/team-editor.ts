import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, effect, ElementRef, inject, input, output, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { Observable } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TeamEditorAddComponent } from '../team-editor-add/team-editor-add';
import { TeamEditorCanvasComponent } from '../team-editor-canvas/team-editor-canvas';
import { TeamEditorMemberComponent } from '../team-editor-member/team-editor-member';
import { editorMemberMessage, editorPath, holdsRight, type RelationDraft, type RightMode, type TeamCheck, type TeamDefinition,
  type TeamEditorMember, type TeamEditorState, type TeamIssue, type TeamPublication, type TeamRelation, type TeamScope } from '../team-editor.model';

const NO_ISSUES: readonly TeamIssue[] = [];

@Component({
  selector: 'app-team-editor',
  imports: [LoadingSurfaceComponent, PendingButtonDirective, StatusIndicatorComponent, TeamEditorAddComponent,
    TeamEditorCanvasComponent, TeamEditorMemberComponent],
  templateUrl: './team-editor.html',
  styleUrl: './team-editor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly scope = input.required<TeamScope>();
  readonly scopeLabel = input.required<string>();
  readonly back = output<void>();
  private readonly endpoint = computed(() => editorPath(this.scope()));

  private readonly inspector = viewChild<ElementRef<HTMLElement>>('inspector');
  protected readonly loaded = signal<TeamEditorState | null>(null);
  protected readonly definition = signal<TeamDefinition | null>(null);
  protected readonly selectedId = signal<string | null>(null);
  protected readonly connection = signal<RelationDraft | null>(null);
  protected readonly adding = signal(false);
  protected readonly busy = signal<'load' | 'check' | 'publish' | null>('load');
  private readonly reloadCount = signal(0);
  protected readonly error = signal('');
  protected readonly stale = signal(false);
  protected readonly result = signal<TeamCheck | null>(null);
  protected readonly published = signal(false);

  protected readonly dirty = computed(() => JSON.stringify(this.definition()) !== JSON.stringify(this.loaded()?.definition));
  protected readonly errors = computed(() => this.result()?.issues.filter(issue => issue.severity === 'error').length ?? 0);
  protected readonly warnings = computed(() => this.result()?.issues.filter(issue => issue.severity === 'warning').length ?? 0);
  protected readonly members = computed(() => new Map(this.loaded()?.members.map(member => [member.id, member])));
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
      this.select(null);
      this.invalidateCheck();
      this.stale.set(false);
      this.busy.set('load');
      const request = this.http.post<TeamEditorState>(endpoint + '/load', null).subscribe({
        next: state => {
          this.loaded.set(state);
          this.definition.set(state.definition);
          this.select(state.definition.members[0] ?? null);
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
    this.connection.set(null);
    this.adding.set(true);
  }

  protected startConnection(connection: RelationDraft): void {
    if (this.busy() || this.adding()) return;
    this.select(connection.from);
    this.connection.set(connection);
  }

  protected add({ member, activated }: { member: TeamEditorMember; activated: boolean }): void {
    const loaded = this.loaded();
    const definition = this.definition();
    if (!loaded || !definition || definition.members.includes(member.id)) return;
    if (activated) this.loaded.set({
      ...loaded, members: [...loaded.members, member],
      roles: loaded.roles.map(role => role.id === member.roleId
        ? { ...role, availableSlots: Math.max(0, role.availableSlots - 1) } : role),
    });
    this.edit({ ...definition, members: [...definition.members, member.id] });
    this.select(member.id);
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

  protected check(): void {
    const draft = this.definition();
    if (!draft || this.busy()) return;
    this.run('check', this.http.post<TeamCheck>(this.endpoint() + '/check', draft), check => this.result.set(check));
  }

  protected publish(): void {
    const state = this.loaded();
    const definition = this.definition();
    if (!state || !definition || !this.canPublish()) return;
    this.run('publish', this.http.post<TeamPublication>(this.endpoint() + '/publish', { definition, baseVersion: state.version }),
      result => {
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

  private run<T>(action: 'check' | 'publish', request: Observable<T>, complete: (value: T) => void): void {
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
        if (failure instanceof HttpErrorResponse && failure.error?.error === 'team-version-changed') {
          this.stale.set(true);
        }
        this.error.set(editorMemberMessage(failure, action === 'check' ? 'The draft could not be checked.' : 'The draft could not be published.'));
      },
    });
  }

  private edit(definition: TeamDefinition): void {
    this.definition.set(definition);
    this.invalidateCheck();
  }

  private invalidateCheck(): void {
    this.result.set(null);
    this.published.set(false);
    this.error.set('');
  }
}
