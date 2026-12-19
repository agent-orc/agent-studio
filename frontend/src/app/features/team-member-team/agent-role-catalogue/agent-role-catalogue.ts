import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import type { RegistryProjectSummary } from '../../../models/task.model';
import type { TeamMemberEntry, SteeringActivationPreview } from '../team-member-team-view/team-member-team.model';
import { SteeringActivationPreviewComponent } from '../steering-activation-preview/steering-activation-preview';
import { VersionHistoryComponent } from '../../decision-records/version-history/version-history.component';

@Component({
  selector: 'app-agent-role-catalogue',
  imports: [NgTemplateOutlet, StatusIndicatorComponent, SteeringActivationPreviewComponent, VersionHistoryComponent, DisclosureMarkerComponent],
  templateUrl: './agent-role-catalogue.html',
  styleUrl: './agent-role-catalogue.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AgentRoleCatalogueComponent {
  readonly roles = input.required<readonly TeamMemberEntry[]>();
  readonly entries = input.required<readonly TeamMemberEntry[]>();
  readonly projects = input.required<readonly RegistryProjectSummary[]>();
  readonly owner = input.required<boolean>();
  readonly busy = input.required<boolean>();
  readonly verification = input<TemplateRef<unknown> | null>(null);
  readonly preview = input<SteeringActivationPreview | null>(null);
  readonly activated = output<TeamMemberEntry>();
  readonly researchRequested = output<TeamMemberEntry>();
  readonly projectCreated = output<{ roleId: string; projectId: string }>();
  readonly steeringPreviewed = output<void>();
  readonly steeringConfirmed = output<void>();
  readonly closed = output<void>();
  readonly projectSelection = signal<{ roleId: string; projectId: string } | null>(null);
  /** AGT-4976: the agent role whose descriptor revisions are open below its row. */
  readonly historyRole = signal<string | null>(null);

  toggleHistory(roleId: string): void {
    this.historyRole.update(open => open === roleId ? null : roleId);
  }

  private readonly projectCounts = computed(() => {
    const counts = new Map<string, number>();
    for (const { activation } of this.entries()) {
      if (activation?.place?.kind !== 'project' || activation.state === 'retired') continue;
      const key = `${activation.roleId}/${activation.place.id}`;
      counts.set(key, (counts.get(key) ?? 0) + 1);
    }
    return counts;
  });

  private readonly memberCounts = computed(() => {
    const counts = new Map<string, number>();
    for (const entry of this.entries()) {
      if (!entry.activation || entry.activation.state === 'retired') continue;
      const role = entry.activation.roleId ?? entry.id;
      counts.set(role, (counts.get(role) ?? 0) + 1);
    }
    return counts;
  });

  memberCount(roleId: string): number { return this.memberCounts().get(roleId) ?? 0; }

  projectOptions(role: TeamMemberEntry): readonly RegistryProjectSummary[] {
    if (role.id === 'steering' || !role.descriptor.places?.includes('project')) return [];
    return this.projects().filter(project => !project.archived
      && (this.projectCounts().get(`${role.id}/${project.id}`) ?? 0) < (role.descriptor.maxPerPlace ?? 1));
  }

  selectedProjectId(role: TeamMemberEntry, projects: readonly RegistryProjectSummary[]): string {
    const selection = this.projectSelection();
    return selection?.roleId === role.id && projects.some(project => project.id === selection.projectId)
      ? selection.projectId : '';
  }

  createProject(role: TeamMemberEntry): void {
    const selection = this.projectSelection();
    if (selection?.roleId === role.id && this.projectOptions(role).some(project => project.id === selection.projectId))
      this.projectCreated.emit(selection);
  }
}
