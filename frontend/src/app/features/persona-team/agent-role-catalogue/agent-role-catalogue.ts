import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, TemplateRef, computed, input, output, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { RegistryProjectSummary } from '../../../models/task.model';
import type { PersonaEntry, SteeringActivationPreview } from '../persona-team-view/persona-team.model';
import { SteeringActivationPreviewComponent } from '../steering-activation-preview/steering-activation-preview';

@Component({
  selector: 'app-agent-role-catalogue',
  imports: [NgTemplateOutlet, StatusIndicatorComponent, SteeringActivationPreviewComponent],
  templateUrl: './agent-role-catalogue.html',
  styleUrl: './agent-role-catalogue.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AgentRoleCatalogueComponent {
  readonly roles = input.required<readonly PersonaEntry[]>();
  readonly entries = input.required<readonly PersonaEntry[]>();
  readonly projects = input.required<readonly RegistryProjectSummary[]>();
  readonly owner = input.required<boolean>();
  readonly busy = input.required<boolean>();
  readonly verification = input<TemplateRef<unknown> | null>(null);
  readonly preview = input<SteeringActivationPreview | null>(null);
  readonly activated = output<PersonaEntry>();
  readonly researchRequested = output<PersonaEntry>();
  readonly projectCreated = output<{ roleId: string; projectId: string }>();
  readonly steeringPreviewed = output<void>();
  readonly steeringConfirmed = output<void>();
  readonly closed = output<void>();
  readonly projectSelection = signal<{ roleId: string; projectId: string } | null>(null);

  private readonly projectCounts = computed(() => {
    const counts = new Map<string, number>();
    for (const { activation } of this.entries()) {
      if (activation?.place?.kind !== 'project' || activation.state === 'retired') continue;
      const key = `${activation.roleId}/${activation.place.id}`;
      counts.set(key, (counts.get(key) ?? 0) + 1);
    }
    return counts;
  });

  projectOptions(role: PersonaEntry): readonly RegistryProjectSummary[] {
    if (role.id === 'steering' || !role.descriptor.places?.includes('project')) return [];
    return this.projects().filter(project => !project.archived
      && (this.projectCounts().get(`${role.id}/${project.id}`) ?? 0) < (role.descriptor.maxPerPlace ?? 1));
  }

  selectedProjectId(role: PersonaEntry, projects: readonly RegistryProjectSummary[]): string {
    const selection = this.projectSelection();
    return selection?.roleId === role.id && projects.some(project => project.id === selection.projectId)
      ? selection.projectId : '';
  }

  createProject(role: PersonaEntry): void {
    const selection = this.projectSelection();
    if (selection?.roleId === role.id && this.projectOptions(role).some(project => project.id === selection.projectId))
      this.projectCreated.emit(selection);
  }
}
