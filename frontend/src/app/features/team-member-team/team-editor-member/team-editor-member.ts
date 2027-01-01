import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { TeamEditorAcceptanceComponent } from '../team-editor-acceptance/team-editor-acceptance';
import { CARD_ACCEPTANCE, type AcceptanceChange } from '../team-acceptance.model';
import { RELATION_KINDS, RIGHT_MODES, TEAM_RELATIONS, TEAM_RIGHTS, holdsRight, isTeamGrant, type RelationDraft, type RelationKind,
  type RightMode, type TeamEditorMember, type TeamEditorOperation, type TeamIssue, type TeamRelation, type TeamRight } from '../team-editor.model';

const INCOMING_LABELS: Record<RelationKind, string> = {
  'reports-to': 'Reported to by',
  'escalates-to': 'Escalation from',
  'second-opinion-for': 'Second opinion from',
  'decides-disputes-of': 'Disputes decided by',
  'informs': 'Informed by',
  'hands-off-to': 'Receives handoff from',
};

@Component({
  selector: 'app-team-editor-member',
  imports: [FormsModule, StatusIndicatorComponent, TeamEditorAcceptanceComponent],
  templateUrl: './team-editor-member.html',
  styleUrl: './team-editor-member.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorMemberComponent {
  readonly member = input.required<TeamEditorMember>();
  readonly team = input.required<readonly string[]>();
  readonly workspaceMembers = input.required<readonly string[]>();
  readonly members = input.required<ReadonlyMap<string, TeamEditorMember>>();
  readonly relations = input.required<readonly TeamRelation[]>();
  readonly rights = input.required<readonly TeamRight[]>();
  readonly operations = input.required<readonly TeamEditorOperation[]>();
  readonly issues = input.required<readonly TeamIssue[]>();
  readonly connection = input<RelationDraft | null>(null);
  readonly disabled = input(false);
  readonly connectionChange = output<RelationDraft | null>();
  readonly relationSave = output<RelationDraft>();
  readonly relationRemove = output<number>();
  readonly changeRight = output<{ kind: string; right: RightMode | null }>();
  readonly changeAcceptance = output<AcceptanceChange>();
  readonly removeMember = output<void>();

  protected readonly labels = TEAM_RELATIONS;
  protected readonly kinds = RELATION_KINDS;
  protected readonly modes = RIGHT_MODES;
  protected readonly modeLabel = TEAM_RIGHTS;
  protected readonly teamGrant = isTeamGrant;
  protected readonly isTop = computed(() => {
    const reporting = new Set(this.relations().filter(relation => relation.kind === 'reports-to').map(relation => relation.from));
    const roots = this.team().filter(id => !reporting.has(id));
    return roots.length === 1 && roots[0] === this.member().id;
  });
  protected readonly kind = signal('');
  protected readonly assigned = computed(() => this.rights().filter(right => holdsRight(this.member(), right)));
  protected readonly operationList = computed(() => {
    const operations = this.operations();
    const known = new Set(operations.map(operation => operation.id));
    return [...operations, ...this.assigned().filter(right => !known.has(right.decisionKind))
      .map(right => ({ id: right.decisionKind, title: right.decisionKind, ownerOnly: true }))];
  });
  protected readonly operation = computed(() => {
    const options = this.operationList();
    const active = this.kind() || this.assigned()[0]?.decisionKind || this.member().grantable[0];
    return options.find(operation => operation.id === active) ?? options.find(operation => operation.ownerOnly);
  });
  protected readonly explicitRight = computed(() =>
    this.assigned().find(right => right.decisionKind === this.operation()?.id));
  protected readonly acceptance = computed(() => {
    const right = this.explicitRight();
    return right?.decisionKind === CARD_ACCEPTANCE && right.right === 'with-second-opinion' ? right : null;
  });
  protected readonly rows = computed(() => {
    const id = this.member().id;
    return this.relations().flatMap((relation, index) => {
      if (relation.from === id) return [{ relation, index, label: TEAM_RELATIONS[relation.kind].label, peer: relation.to }];
      if (relation.to === id && !relation.targetTeam) return [{ relation, index, label: INCOMING_LABELS[relation.kind], peer: relation.from }];
      return [];
    });
  });
  protected readonly destinations = computed(() => {
    const connection = this.connection();
    const local = this.team().filter(id => id !== connection?.from || id === connection.to)
      .map(id => ({ id, key: id, external: false }));
    return connection?.kind === 'escalates-to'
      ? [...local, ...this.workspaceMembers().map(id => ({ id, key: 'workspace:' + id, external: true }))]
      : local;
  });

  protected name(id: string): string {
    return this.members().get(id)?.name ?? id;
  }

  protected startRelation(): void {
    this.connectionChange.emit({ from: this.member().id, to: '' });
  }

  protected pickKind(connection: RelationDraft, kind: RelationKind): void {
    this.connectionChange.emit({
      ...connection, kind,
      ...(kind === 'informs' ? { what: connection.what || 'report' } : { what: null, when: null }),
      ...(connection.targetTeam && kind !== 'escalates-to' ? { targetTeam: null, to: '' } : {}),
    });
  }

  protected pickDestination(connection: RelationDraft, key: string): void {
    const target = this.destinations().find(candidate => candidate.key === key);
    this.connectionChange.emit({ ...connection, to: target?.id ?? '', targetTeam: target?.external ? 'workspace' : null });
  }

  protected updateRight(operation: TeamEditorOperation, right: RightMode | null): void {
    if (!this.disabled()) this.changeRight.emit({ kind: operation.id, right });
  }
}
