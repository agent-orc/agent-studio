import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { OwnerStepUpComponent } from '../../../components/owner-step-up/owner-step-up';
import { stepUpErrorCode } from '../../../services/step-up-error';
import { editorMemberMessage, type TeamEditorMember, type TeamEditorRole, type TeamScope } from '../team-editor.model';

interface CreatedMember {
  instanceId: string;
  displayName: string;
  handle: string;
  previousHandles: string[];
  roleId: string;
  descriptor: { title: string };
  descriptorRevision: string;
  state: string;
  place: TeamEditorMember['place'];
  operations: string[];
}

@Component({
  selector: 'app-team-editor-add',
  imports: [FormsModule, OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './team-editor-add.html',
  styleUrl: './team-editor-add.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TeamEditorAddComponent {
  private readonly http = inject(HttpClient);
  private readonly destroyRef = inject(DestroyRef);
  readonly scope = input.required<TeamScope>();
  readonly roles = input.required<readonly TeamEditorRole[]>();
  readonly members = input.required<readonly TeamEditorMember[]>();
  readonly inTeam = input.required<readonly string[]>();
  readonly added = output<{ member: TeamEditorMember; activated: boolean }>();
  readonly closed = output<void>();

  protected readonly roleId = signal('');
  protected readonly memberId = signal('');
  protected readonly busy = signal(false);
  protected readonly verification = signal(false);
  protected readonly error = signal('');
  protected readonly candidates = computed(() => {
    const included = new Set(this.inTeam());
    return this.members().filter(member => member.roleId === this.roleId() && member.state !== 'retired' && !included.has(member.id));
  });
  protected readonly choices = computed(() => {
    const attachedRoles = new Set(this.members()
      .filter(member => member.state !== 'retired' && !this.inTeam().includes(member.id)).map(member => member.roleId));
    return this.roles().filter(role => role.availableSlots > 0 || attachedRoles.has(role.id));
  });
  protected readonly role = computed(() => this.choices().find(role => role.id === this.roleId()));
  protected readonly canCreate = computed(() => (this.role()?.availableSlots ?? 0) > 0);

  protected chooseRole(role: string): void {
    this.roleId.set(role);
    this.memberId.set('');
    this.error.set('');
  }

  protected addExisting(): void {
    const member = this.candidates().find(candidate => candidate.id === this.memberId());
    if (member) this.added.emit({ member, activated: false });
  }

  protected create(): void {
    if (!this.canCreate() || this.busy()) return;
    const { workspaceId, projectId } = this.scope();
    this.busy.set(true);
    this.error.set('');
    this.http.post<CreatedMember>(`/api/workspaces/${encodeURIComponent(workspaceId)}/team-members/instances`, {
      roleId: this.roleId(),
      place: { kind: projectId ? 'project' : 'workspace', id: projectId ?? workspaceId },
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: member => {
        this.added.emit({ activated: true, member: {
          id: member.instanceId, name: member.displayName, handle: member.handle, previousHandles: member.previousHandles,
          roleId: member.roleId, role: member.descriptor.title, revision: member.descriptorRevision,
          state: member.state, place: member.place, grantable: member.operations,
        } });
      },
      error: failure => {
        this.busy.set(false);
        this.verification.set(stepUpErrorCode(failure) === 'step-up-required');
        this.error.set(editorMemberMessage(failure, 'The team member could not be activated.'));
      },
    });
  }
}
