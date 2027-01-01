import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { CurrencyPipe, DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { afterRenderEffect, ChangeDetectionStrategy, Component, computed, effect, ElementRef, inject, input, output, signal, TemplateRef, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { MemberButtonComponent } from '../../member-menu';
import { MemberPictureComponent } from '../member-picture/member-picture';
import { TeamMemberSettingsComponent } from '../team-member-settings/team-member-settings';
import { catchError, from, map, mergeMap, of } from 'rxjs';
import { holdsRight, TEAM_RELATIONS, TEAM_RIGHTS, type TeamEditorState, type TeamRelation } from '../team-editor.model';
import type { TeamMemberProfile } from '../team-member-profile/team-member-profile';
import { goalBudgetLine, matchesMemberName, shortMemberName, type TeamMemberCard } from '../team-member-team-view/team-member-team.model';
import { standsStillFor, type TeamStandstill } from '../../../models/team-standstill.model';
import type { RegistryWorkspaceListItem } from '../../../models/task.model';
import { reportingLines, relationLine, type Box, type TierBox } from './team-roster.lines';
import { framedTiers, MEMBER_STATES, PERMISSION_ENDED, rosterMembers, rosterTiers, SESSIONS_FAIL, type RosterMember } from './team-roster.model';

interface ChartConnector {
  path: string;
  related: boolean;
}

/** Card width and gap of the chart in rem and px, as in `.member-node` and `.tier-members`. */
const CARD_REM = 13;
const CARD_GAP = 12;
/** Below this chart width (a phone) the cards take the full width and no lines are drawn. */
const LINES_FROM_REM = 23;

@Component({
  selector: 'app-team-roster',
  imports: [AppTooltipDirective, CurrencyPipe, DatePipe, DecimalPipe, LoadingSurfaceComponent, MemberButtonComponent, MemberPictureComponent, StatusIndicatorComponent, StudioIconComponent, TeamMemberSettingsComponent],
  templateUrl: './team-roster.html',
  styleUrl: './team-roster.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamRosterComponent {
  private readonly http = inject(HttpClient);
  readonly workspace = input.required<RegistryWorkspaceListItem>();
  readonly cards = input.required<readonly TeamMemberCard[]>();
  readonly team = input<TeamEditorState | null>(null);
  readonly standstill = input<TeamStandstill | null>(null);
  /** The way to the page "Look and voice" per member, for the Owner. */
  readonly looks = input<ReadonlyMap<string, { readonly href: string; readonly summary: string }>>(new Map());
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
  protected readonly tiers = computed(() => rosterTiers(
    this.members().map(member => ({ ...member, name: this.cardName(member) })), this.relations()));
  /** The number of cards that fit into one line; 0 when the rows stack without lines. */
  protected readonly cardsPerLine = signal(0);
  protected readonly stacked = computed(() => this.cardsPerLine() === 0);
  protected readonly rows = computed(() => {
    const tiers = this.tiers();
    const framed = framedTiers(tiers, this.cardsPerLine());
    return tiers.map((tier, index) => ({ ...tier, framed: !this.stacked() && framed[index],
      grouped: (this.stacked() || framed[index]) && (tier.detached || tier.groups.length > 1),
      lanes: framed[index] ? 1 : Math.max(1, new Set(tier.groups.flatMap(group => group.managers)).size) }));
  });
  /** Named on the cards only when the members work for different projects. */
  private readonly severalProjects = computed(() => new Set(this.cards().flatMap(({ entry }) =>
    entry.activation?.place?.kind === 'project' ? [entry.activation.place.id] : [])).size > 1);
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
      this.rows();
      const relations = this.relations();
      const selected = this.selected()?.id;
      const observer = new ResizeObserver(() => this.draw(chart, relations, selected));
      observer.observe(chart);
      for (const part of chart.querySelectorAll('h2, [data-member-id]')) observer.observe(part);
      onCleanup(() => observer.disconnect());
    } });
  }

  private draw(chart: HTMLElement, relations: readonly TeamRelation[], selected: string | undefined): void {
    const style = getComputedStyle(chart);
    const width = chart.clientWidth - parseFloat(style.paddingInlineStart) - parseFloat(style.paddingInlineEnd);
    const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
    this.cardsPerLine.set(width < LINES_FROM_REM * rem ? 0 : Math.floor((width + CARD_GAP) / (CARD_REM * rem + CARD_GAP)));
    if (this.stacked()) {
      this.connections.set([]);
      return;
    }
    const origin = chart.getBoundingClientRect();
    const box = (element: Element): Box => {
      const rect = element.getBoundingClientRect();
      const [left, top] = [rect.left - origin.left - chart.clientLeft, rect.top - origin.top - chart.clientTop];
      return { left, top, right: left + rect.width, bottom: top + rect.height };
    };
    const rows = this.rows();
    const tiers = [...chart.querySelectorAll<HTMLElement>('.tier')].map((tier, index): TierBox => ({
      label: box(tier.querySelector('h2')!),
      body: box(tier.querySelector('.tier-members')!),
      cards: new Map([...tier.querySelectorAll<HTMLElement>('[data-member-id]')].map(node => [node.dataset['memberId']!, box(node)])),
      framed: rows[index]?.framed ?? false,
    }));
    const managers = new Map(rows.flatMap(row => row.groups.flatMap(group =>
      group.members.map(member => [member.id, row.detached ? [] : group.managers] as const))));
    const related = relations.filter(relation => relation.kind !== 'reports-to' && (relation.from === selected || relation.to === selected));
    this.connections.set([
      ...tiers.slice(1).flatMap((tier, index) => reportingLines(tiers[index], tier, managers)).map(path => ({ path, related: false })),
      ...related.flatMap(relation => relationLine(tiers, relation.from, relation.to) ?? []).map(path => ({ path, related: true })),
    ]);
  }

  protected select(id: string): void {
    this.selectedId.set(id);
    this.editing.set(false);
  }

  protected displayName(member: RosterMember): string {
    const entry = member.card?.entry;
    return entry?.activation?.name ? shortMemberName(member.name, entry.activation.roleId ?? entry.id, member.role) : member.name;
  }

  protected place(member: RosterMember): string {
    const place = member.card?.entry.activation?.place;
    const workspace = this.workspace();
    if (place?.kind === 'project') {
      const project = workspace.projects.find(row => row.id === place.id);
      return project?.shortCode || project?.displayName || place.id;
    }
    if (place?.kind === 'workspace') return workspace.displayName;
    return place?.kind === 'installation' || !member.card ? 'Installation' : '';
  }

  /** The name without the project, which the card shows behind the role or not at all. */
  private cardName(member: RosterMember): string {
    const end = ' · ' + this.place(member);
    return member.card?.entry.activation?.place?.kind === 'project' && member.name.endsWith(end)
      ? member.name.slice(0, -end.length) : member.name;
  }

  protected cardRole(member: RosterMember): string {
    const inProject = member.card?.entry.activation?.place?.kind === 'project';
    return [member.role, this.departmentIds().has(member.id) ? 'Department' : '',
      inProject && this.severalProjects() ? this.place(member) : ''].filter(Boolean).join('\u00a0· ');
  }

  /** A member that stands still says why instead of Active or Shadow (AGT-5391). */
  protected status(member: RosterMember) {
    const state = member.card?.entry.activation?.state ?? 'inactive';
    if (state === 'active' || state === 'shadow') {
      if (standsStillFor(this.standstill(), 'permission-ended', member.id)) return PERMISSION_ENDED;
      if (standsStillFor(this.standstill(), 'sessions-failed', member.id)) return SESSIONS_FAIL;
    }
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
