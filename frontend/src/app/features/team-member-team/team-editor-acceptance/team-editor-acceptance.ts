import { ChangeDetectionStrategy, Component, computed, input, output, signal } from '@angular/core';
import { ACCEPTANCE_MODES, CARD_ACCEPTANCE, CARD_KINDS, sameCardKind, secondOpinionGiver, type AcceptanceChange } from '../team-acceptance.model';
import { holdsRight, type RelationDraft, type TeamEditorMember, type TeamRelation, type TeamRight } from '../team-editor.model';

/** What two members may do with held cards, and which cards the Owner keeps (AGT-5472). */
@Component({
  selector: 'app-team-editor-acceptance',
  templateUrl: './team-editor-acceptance.html',
  styleUrl: './team-editor-acceptance.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorAcceptanceComponent {
  readonly member = input.required<TeamEditorMember>();
  readonly right = input.required<TeamRight>();
  readonly rights = input.required<readonly TeamRight[]>();
  readonly team = input.required<readonly string[]>();
  readonly members = input.required<ReadonlyMap<string, TeamEditorMember>>();
  readonly relations = input.required<readonly TeamRelation[]>();
  readonly disabled = input(false);
  readonly changed = output<AcceptanceChange>();
  readonly relationAdd = output<RelationDraft>();

  protected readonly modes = ACCEPTANCE_MODES;
  protected readonly mode = computed(() => this.right().mode ?? 'shadow');
  private readonly kept = computed(() => this.right().ownerKeptCardKinds ?? []);
  /** Names from a hand-edited file stay visible, so the Owner can also remove them. */
  protected readonly kinds = computed(() => {
    const other = this.kept().filter(kind => !CARD_KINDS.some(option => sameCardKind(option.value, kind)));
    return [...CARD_KINDS, ...[...new Set(other)].map(value => ({ value, label: value }))]
      .map(option => ({ ...option, kept: this.kept().some(kind => sameCardKind(kind, option.value)) }));
  });

  protected readonly giver = computed(() => {
    const id = secondOpinionGiver(this.relations(), this.member().id);
    return id ? { id, name: this.name(id), state: this.members().get(id)?.state } : null;
  });
  /** A member who decides this member's disputes cannot also give the second opinion. */
  protected readonly candidates = computed(() => {
    const id = this.member().id;
    const deciders = new Set(this.relations()
      .filter(relation => relation.kind === 'decides-disputes-of' && relation.to === id).map(relation => relation.from));
    return this.team().filter(other => other !== id && !deciders.has(other)
      && ['active', 'shadow'].includes(this.members().get(other)?.state ?? '')).map(other => ({ id: other, name: this.name(other) }));
  });
  protected readonly choice = signal('');
  protected readonly chosen = computed(() =>
    this.candidates().find(candidate => candidate.id === this.choice()) ?? this.candidates()[0]);

  protected readonly effect = computed(() => {
    const giver = this.giver();
    if (!giver) return '';
    return this.mode() === 'act'
      ? `${this.member().name} decides, ${giver.name} gives an independent second opinion. If they disagree, the card stays with you.`
      : `${this.member().name} advises, ${giver.name} gives an independent second opinion. Every card stays with you.`;
  });
  /** Why the server would leave every card with the Owner despite this right. */
  protected readonly obstacle = computed(() => {
    if (!this.right().team.projectId) return 'Only the team of a project judges its cards. This right has no effect in the workspace team.';
    if (this.rights().some(right => right.decisionKind === CARD_ACCEPTANCE && !holdsRight(this.member(), right))) {
      return 'This decision has more than one holder, so every card stays with you.';
    }
    const giver = this.giver();
    if (!giver) return '';
    const allowed = this.mode() === 'act' ? ['active'] : ['active', 'shadow'];
    const waiting = [this.member(), giver].filter(person => !allowed.includes(person.state ?? '')).map(person => person.name);
    if (!waiting.length) return '';
    return `${waiting.join(' and ')} ${waiting.length > 1 ? 'are' : 'is'} not active. Until then no card is judged and every card stays with you.`;
  });

  protected keep(kind: string, keep: boolean): void {
    const others = this.kept().filter(entry => !sameCardKind(entry, kind));
    this.changed.emit({ ownerKeptCardKinds: keep ? [...others, kind] : others });
  }

  protected addGiver(): void {
    const giver = this.chosen();
    if (giver) this.relationAdd.emit({ kind: 'second-opinion-for', from: giver.id, to: this.member().id });
  }

  private name(id: string): string {
    return this.members().get(id)?.name ?? id;
  }
}
