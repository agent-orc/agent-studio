import { CurrencyPipe, DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { afterRenderEffect, ChangeDetectionStrategy, Component, computed, effect, ElementRef, inject, input, output, signal, TemplateRef, viewChild, viewChildren } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TeamMemberSettingsComponent } from '../team-member-settings/team-member-settings';
import { catchError, from, map, mergeMap, of } from 'rxjs';
import { holdsRight, TEAM_RELATIONS, TEAM_RIGHTS, type TeamEditorState, type TeamRelation } from '../team-editor.model';
import type { TeamMemberProfile } from '../team-member-profile/team-member-profile';
import { goalBudgetLine, matchesMemberName, shortMemberName, type TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { MEMBER_STATES, rosterMembers, rosterTiers, type RosterMember } from './team-roster.model';

interface ChartConnector {
  path: string;
  relation: TeamRelation;
  label: string;
}

@Component({
  selector: 'app-team-roster',
  imports: [CurrencyPipe, DatePipe, DecimalPipe, LoadingSurfaceComponent, StatusIndicatorComponent, TeamMemberSettingsComponent],
  templateUrl: './team-roster.html',
  styleUrl: './team-roster.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamRosterComponent {
  private readonly http = inject(HttpClient);
  readonly workspace = input.required<RegistryWorkspaceListItem>();
  readonly cards = input.required<readonly TeamMemberCard[]>();
  readonly team = input<TeamEditorState | null>(null);
  readonly departmentIds = input<ReadonlySet<string>>(new Set());
  readonly view = input.required<'chart' | 'members'>();
  readonly owner = input(false);
  readonly modelCategories = input<readonly string[]>([]);
  readonly verification = input<TemplateRef<unknown>>();
  readonly disabled = input(false);
  readonly openMember = output<string>();
  readonly saved = output<void>();
  readonly failed = output<{ failure: unknown; member: string }>();

  protected readonly goalBudgetLine = goalBudgetLine;
  protected readonly selectedId = signal<string | null>(null);
  protected readonly editing = signal(false);
  protected readonly search = signal('');
  protected readonly profiles = signal<ReadonlyMap<string, TeamMemberProfile | null>>(new Map());
  protected readonly members = computed(() => rosterMembers(this.cards(), this.team()));
  protected readonly memberNames = computed(() => new Map(this.members().map(member => [member.id, member.name])));
  protected readonly relations = computed(() => this.team()?.definition.relations ?? []);
  protected readonly tiers = computed(() => rosterTiers(this.members(), this.relations(), this.departmentIds()));
  protected readonly selected = computed<RosterMember | undefined>(() => this.members().find(member => member.id === this.selectedId())
    ?? this.members().find(member => member.card) ?? this.members()[0]);
  protected readonly filtered = computed(() => {
    const query = this.search().trim().toLowerCase();
    return this.members().filter(member => member.name.toLowerCase().includes(query)
      || (member.card && matchesMemberName(member.card.entry, query)));
  });
  protected readonly selectedRelations = computed(() => this.relations().filter(relation =>
    relation.from === this.selected()?.id || relation.to === this.selected()?.id));
  protected readonly reportsTo = computed(() => this.selectedRelations().filter(relation =>
    relation.kind === 'reports-to' && relation.from === this.selected()?.id));
  protected readonly selectedRights = computed(() => {
    const team = this.team();
    const member = team?.members.find(row => row.id === this.selected()?.id);
    return team && member ? team.definition.rights.filter(right => holdsRight(member, right)) : [];
  });
  protected readonly relationLabels = TEAM_RELATIONS;
  protected readonly rightLabels = TEAM_RIGHTS;
  protected readonly connections = signal<ChartConnector[]>([]);
  private readonly chart = viewChild<ElementRef<HTMLElement>>('chart');
  private readonly nodes = viewChildren<ElementRef<HTMLElement>>('node');

  constructor() {
    effect(onCleanup => {
      const workspace = this.workspace().id;
      const members = this.cards();
      this.profiles.set(new Map());
      if (!this.owner()) return;

      const ids = members.flatMap(({ entry }) => entry.activation?.instanceId ? [entry.activation.instanceId] : []);
      const endpoint = '/api/workspaces/' + encodeURIComponent(workspace) + '/team-members/instances/';
      const request = from(ids).pipe(mergeMap(id => this.http.get<TeamMemberProfile>(
        endpoint + encodeURIComponent(id) + '/profile').pipe(
          map(profile => profile?.costs ? profile : null),
          catchError(() => of(null)),
          map(profile => [id, profile] as const),
        ), 4)).subscribe(([id, profile]) => this.profiles.update(rows => new Map(rows).set(id, profile)));
      onCleanup(() => request.unsubscribe());
    });

    afterRenderEffect({ read: onCleanup => {
      const chart = this.chart()?.nativeElement;
      if (!chart) return;
      const nodes = this.nodes().map(node => node.nativeElement);
      const relations = this.relations();
      const names = this.memberNames();
      const selected = this.selected()?.id;
      const observer = new ResizeObserver(() => this.draw(chart, nodes, relations, names, selected));
      observer.observe(chart);
      for (const node of nodes) observer.observe(node);
      onCleanup(() => observer.disconnect());
    } });
  }

  private draw(chart: HTMLElement, nodes: HTMLElement[], relations: TeamRelation[],
    names: ReadonlyMap<string, string>, selected: string | undefined): void {
    const origin = chart.getBoundingClientRect();
    const positions = new Map(nodes.map(node => {
      const rect = node.getBoundingClientRect();
      return [node.dataset['memberId'], {
        x: rect.left + rect.width / 2 - origin.left, top: rect.top - origin.top, bottom: rect.bottom - origin.top,
      }] as const;
    }));
    this.connections.set(relations.flatMap(relation => {
      const reporting = relation.kind === 'reports-to';
      if (!reporting && relation.from !== selected && relation.to !== selected) return [];
      const from = positions.get(relation.from);
      const to = positions.get(relation.to);
      if (!from || !to || from === to) return [];
      const [upper, lower] = from.top <= to.top ? [from, to] : [to, from];
      const mid = (upper.bottom + lower.top) / 2;
      const path = from.top === to.top
        ? `M ${from.x} ${from.bottom} V ${from.bottom + 12} H ${to.x} V ${to.bottom}`
        : `M ${upper.x} ${upper.bottom} V ${mid} H ${lower.x} V ${lower.top}`;
      return [{ path, relation, label: `${names.get(relation.from)} · ${TEAM_RELATIONS[relation.kind]} · ${names.get(relation.to)}` }];
    }));
  }

  protected select(id: string): void {
    this.selectedId.set(id);
    this.editing.set(false);
  }

  protected displayName(member: RosterMember): string {
    const entry = member.card?.entry;
    return entry?.activation?.name ? shortMemberName(member.name, entry.activation.roleId ?? entry.id, member.role) : member.name;
  }

  protected place(member: RosterMember, inChart = false): string {
    const place = member.card?.entry.activation?.place;
    const workspace = this.workspace();
    if (place?.kind === 'project') {
      const project = workspace.projects.find(row => row.id === place.id);
      return project?.shortCode || project?.displayName || place.id;
    }
    if (place?.kind === 'workspace') return inChart ? '' : workspace.displayName;
    return place?.kind === 'installation' || !member.card ? 'Installation' : '';
  }

  protected status(member: RosterMember) {
    const state = member.card?.entry.activation?.state ?? 'inactive';
    return MEMBER_STATES[state] ?? { label: state, tone: 'neutral' as const };
  }

  protected model(member: RosterMember) {
    return this.profiles().get(member.id)?.models.find(model => model.toUtc === null);
  }

  /** The last used model, the planned one before the first run, or the category while no profile is known. */
  protected modelLine(member: RosterMember): string | null {
    const profile = this.profiles().get(member.id);
    if (!profile) return this.modelCategory(member) ?? null;
    return this.model(member)?.model ?? (profile.plannedModel ? profile.plannedModel.model + ' planned' : null);
  }

  protected modelCategory(member: RosterMember): string | null | undefined {
    const entry = member.card?.entry;
    return entry?.activation?.settings?.attributes?.modelCategory ?? entry?.descriptor.model?.capabilityClass;
  }

  protected initials(name: string): string {
    const words = name.trim().split(/\s+/, 2);
    return (words.length === 1 ? Array.from(words[0]).slice(0, 2).join('')
      : words.map(word => Array.from(word)[0] ?? '').join('')).toUpperCase();
  }

  protected context(data: TeamMemberProfile) {
    const amounts = new Map<string, number>();
    for (const source of data.lastContext?.sources ?? []) {
      if (source.tokenCount && source.tokenCount > 0) amounts.set(source.kind, (amounts.get(source.kind) ?? 0) + source.tokenCount);
    }
    const parts = [...amounts].sort((a, b) => b[1] - a[1]);
    return { parts, total: parts.reduce((sum, [, count]) => sum + count, 0) };
  }
}
