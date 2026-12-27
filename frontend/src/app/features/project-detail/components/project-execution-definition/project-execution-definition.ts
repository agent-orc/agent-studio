import { HttpClient } from '@angular/common/http';
import { SettingGroupComponent } from '@studio/ui/components/setting-group/setting-group.component';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { ChangeDetectionStrategy, Component, OnInit, effect, inject, input, signal, untracked } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ProjectPipelineDefinitionComponent } from '../project-pipeline-definition/project-pipeline-definition';

interface DefinitionIssue {
  path: string;
  code: string;
  message: string;
  line?: number | null;
}

interface CacheManifest {
  block: string;
  key: string;
  state: string;
  unusedRunCount?: number;
  warning?: string | null;
  recovery?: string | null;
}

interface PreparationWarning {
  code: string;
  block: string;
  consecutiveRuns: number;
  message: string;
}

interface PreparationManifest {
  completedAtUtc: string;
  durationMs: number;
  succeeded: boolean;
  subjectSha?: string | null;
  caches: CacheManifest[];
}

interface DefinitionOverride {
  definition: string;
  justification: string;
  updatedAtUtc: string;
}

interface ExecutionDefinitionResponse {
  repositoryDefinition?: string | null;
  definitionSha256?: string | null;
  valid: boolean;
  issues: DefinitionIssue[];
  preparationWarnings?: PreparationWarning[];
  lastManifest?: PreparationManifest | null;
  override?: DefinitionOverride | null;
  source: string;
  branch?: string | null;
  commitSha?: string | null;
}

interface StatusPresentation {
  label: string;
  tone: StatusTone;
}

/** Whether the repository execution definition validated. */
export function executionDefinitionValidity(valid: boolean): StatusPresentation {
  return valid
    ? { label: 'Valid repository definition', tone: 'success' }
    : { label: 'Definition needs attention', tone: 'warning' };
}

/** Outcome of the last preparation manifest. */
export function preparationManifestOutcome(succeeded: boolean): StatusPresentation {
  return succeeded ? { label: 'Passed', tone: 'success' } : { label: 'Failed', tone: 'danger' };
}

const CACHE_TONES: Record<string, StatusTone> = {
  hit: 'success',
  miss: 'neutral',
};

/** Raw executor cache state per block; an unknown state is neutral. */
export function executorCacheTone(state: string): StatusTone {
  return CACHE_TONES[state] ?? 'neutral';
}

interface DefinitionPreview {
  definition: string;
  prepareScript: string;
  detectedStacks: string[];
  reasoning: string;
  reviewCommands: { build: string[]; test: string[]; lint: string[] };
}

@Component({
  selector: 'app-project-execution-definition',
  standalone: true,
  imports: [SettingGroupComponent, SettingRowComponent, PendingButtonDirective, ProjectPipelineDefinitionComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-execution-definition.html',
  styleUrl: './project-execution-definition.scss',
})
export class ProjectExecutionDefinitionComponent implements OnInit {
  readonly projectName = input.required<string>();
  readonly detectOnOpen = input(false);

  private readonly http = inject(HttpClient);
  readonly loading = signal(true);
  readonly saving = signal(false);
  readonly proposing = signal(false);
  readonly previewing = signal(false);
  readonly preview = signal<DefinitionPreview | null>(null);
  readonly data = signal<ExecutionDefinitionResponse | null>(null);
  readonly overrideDefinition = signal('');
  readonly justification = signal('');
  readonly message = signal<string | null>(null);
  readonly error = signal<string | null>(null);

  constructor() {
    effect(() => {
      if (this.detectOnOpen()) untracked(() => this.previewDefinition());
    });
  }

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.http.get<ExecutionDefinitionResponse>(this.url()).subscribe({
      next: response => {
        this.data.set(response);
        this.overrideDefinition.set(response.override?.definition ?? response.repositoryDefinition ?? '');
        this.justification.set(response.override?.justification ?? '');
        this.loading.set(false);
      },
      error: () => {
        this.error.set('Execution definition could not be loaded.');
        this.loading.set(false);
      },
    });
  }

  saveOverride(): void {
    if (!this.overrideDefinition().trim() || !this.justification().trim()) return;
    this.saving.set(true);
    this.message.set(null);
    this.error.set(null);
    this.http.put<DefinitionOverride>(`${this.url()}/override`, {
      definition: this.overrideDefinition(),
      justification: this.justification(),
    }).subscribe({
      next: saved => {
        this.data.update(current => current ? { ...current, override: saved } : current);
        this.message.set('Justified override saved. Runs still read the repository definition from the subject commit.');
        this.saving.set(false);
      },
      error: response => {
        this.error.set(response?.error?.error ?? 'Override could not be saved.');
        this.saving.set(false);
      },
    });
  }

  clearOverride(): void {
    this.saving.set(true);
    this.message.set(null);
    this.error.set(null);
    this.http.delete(`${this.url()}/override`).subscribe({
      next: () => {
        this.data.update(current => current ? { ...current, override: null } : current);
        this.overrideDefinition.set(this.data()?.repositoryDefinition ?? '');
        this.justification.set('');
        this.message.set('Override cleared.');
        this.saving.set(false);
      },
      error: () => {
        this.error.set('Override could not be cleared.');
        this.saving.set(false);
      },
    });
  }

  createProposal(): void {
    this.proposing.set(true);
    this.message.set(null);
    this.error.set(null);
    this.http.post<{ taskId: string }>(`${this.url()}/proposal`, {}).subscribe({
      next: response => {
        this.message.set(`Proposal card ${response.taskId} is ready for review.`);
        this.proposing.set(false);
      },
      error: response => {
        this.error.set(response?.error?.error ?? 'Proposal card could not be created.');
        this.proposing.set(false);
      },
    });
  }

  readonly definitionValidity = executionDefinitionValidity;
  readonly manifestOutcome = preparationManifestOutcome;
  readonly cacheTone = executorCacheTone;

  previewDefinition(): void {
    this.previewing.set(true);
    this.error.set(null);
    this.http.get<DefinitionPreview>(`${this.url()}/proposal-preview`).subscribe({
      next: preview => {
        this.preview.set(preview);
        this.previewing.set(false);
      },
      error: response => {
        this.error.set(response?.error?.error ?? 'Build profile preview could not be loaded.');
        this.previewing.set(false);
      },
    });
  }

  cacheIdentity(cache: CacheManifest): string {
    return `${cache.block}:${cache.key}`;
  }

  private url(): string {
    return `/api/projects/${encodeURIComponent(this.projectName())}/execution`;
  }
}
