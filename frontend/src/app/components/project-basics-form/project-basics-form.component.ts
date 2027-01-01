import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, input, model, signal, viewChild } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { CliModelSelectorComponent } from '../cli-model-selector';
import { MoreOptionsComponent } from '../more-options';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import type { CliModelInfo } from '../../features/cli';
import type { CliType, RegistryProjectSummary, RegistryWorkspaceListItem } from '../../models/task.model';
import {
  PROJECT_COLOR_SWATCHES,
  deriveProjectShortCode,
  normalizeProjectShortCode,
  validateProjectBasics,
  type ProjectBasicsField,
  type ProjectBasicsValue,
} from '../../models/project-basics.model';

@Component({
  selector: 'app-project-basics-form',
  standalone: true,
  imports: [FormsModule, NgTemplateOutlet, CliModelSelectorComponent, MoreOptionsComponent, SettingGroupComponent, SettingRowComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-basics-form.component.html',
  styleUrl: './project-basics-form.component.scss',
})
export class ProjectBasicsFormComponent {
  /** `identity` and `options` are the two parts of the create dialog; the others are settings topics. */
  readonly topic = input.required<'identity' | 'options' | 'general' | 'repository' | 'agents'>();
  /** The dialog stacks label and field; the settings topics use setting rows. */
  readonly stacked = computed(() => this.topic() === 'identity' || this.topic() === 'options');
  /** Shown beside the group heading of a settings topic. */
  readonly projectId = input<string | null>(null);
  readonly mode = input<'create' | 'edit'>('create');
  readonly testidPrefix = input('project-basics');
  readonly disabled = input(false);
  readonly registration = input(false);
  readonly showSubfolder = input(true);
  readonly showValidation = input(false);
  readonly workspaces = input<readonly RegistryWorkspaceListItem[]>([]);
  readonly projects = input<readonly RegistryProjectSummary[]>([]);
  readonly currentProjectId = input<string | null>(null);
  readonly availableModels = input<readonly CliModelInfo[]>([]);

  readonly workspaceId = model('');
  readonly displayName = model('');
  readonly shortCode = model('');
  readonly color = model<string>(PROJECT_COLOR_SWATCHES[0]);
  readonly repositoryPath = model('');
  readonly subfolder = model('');
  readonly repositoryUrl = model('');
  readonly agentOverrideEnabled = model(true);
  readonly cliDefault = model<CliType>('claude');
  readonly modelDefault = model('');

  /** Open shows the field; an error in it opens the section. */
  readonly moreOptionsOpen = signal(false);
  readonly swatches = PROJECT_COLOR_SWATCHES;
  private readonly touched = signal<ReadonlySet<ProjectBasicsField>>(new Set());
  private readonly shortCodeEdited = signal(false);
  private readonly displayNameInput = viewChild<ElementRef<HTMLInputElement>>('displayNameInput');

  readonly value = computed<ProjectBasicsValue>(() => ({
    workspaceId: this.workspaceId(),
    displayName: this.displayName(),
    shortCode: this.shortCode(),
    color: this.color(),
    repositoryPath: this.repositoryPath(),
    subfolder: this.subfolder(),
    repositoryUrl: this.repositoryUrl(),
    agentOverrideEnabled: this.agentOverrideEnabled(),
    cliDefault: this.cliDefault(),
    modelDefault: this.modelDefault(),
  }));

  readonly validation = computed(() => validateProjectBasics(this.value(), {
    registration: this.registration(),
    workspaces: this.workspaces(),
    projects: this.projects(),
    currentProjectId: this.currentProjectId(),
  }));

  constructor() {
    effect(() => {
      if (this.errorFor('subfolder')) this.moreOptionsOpen.set(true);
    });
    effect(() => {
      if (this.mode() === 'create' && !this.displayName() && !this.shortCode()) {
        this.shortCodeEdited.set(false);
        this.touched.set(new Set());
      }
    });
  }

  fieldTestid(field: string): string {
    return `${this.testidPrefix()}-${field}`;
  }

  focusDisplayName(): void {
    this.displayNameInput()?.nativeElement.focus();
  }

  errorFor(field: ProjectBasicsField): string | null {
    if (!this.showValidation() && !this.touched().has(field)) return null;
    return this.validation()[field] ?? null;
  }

  markTouched(field: ProjectBasicsField): void {
    this.touched.update((fields) => new Set([...fields, field]));
  }

  onNameChange(value: string): void {
    this.displayName.set(value);
    if (this.mode() === 'create' && !this.shortCodeEdited()) {
      this.shortCode.set(deriveProjectShortCode(value));
    }
  }

  onCodeChange(value: string): void {
    this.shortCodeEdited.set(true);
    this.shortCode.set(normalizeProjectShortCode(value));
  }

  onAgentCommit(selection: { cliType: CliType; model: string; thinkingLevel: string | null }): void {
    this.cliDefault.set(selection.cliType);
    this.modelDefault.set(selection.model);
  }
}
