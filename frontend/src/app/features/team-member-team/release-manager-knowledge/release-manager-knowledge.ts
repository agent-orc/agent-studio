import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { firstValueFrom } from 'rxjs';

/** The fields of one `GET /api/projects/{id}/deploy/deployments` run this section reads. */
export interface ResponsibleDeployRun {
  id: string;
  environmentId: string;
  state: string;
  createdAtUtc: string;
  responsibleMemberId?: string | null;
  responsibleMemberName?: string | null;
}

/** `GET|PUT /api/projects/{id}/deploy/release-knowledge` (AGT-5140). */
export interface ReleaseKnowledge {
  projectId: string;
  path: string;
  exists: boolean;
  content: string | null;
  digest: string | null;
  missingSections: string[];
  hint: string | null;
  /** Set when the file exists but cannot be read, is a link or is too large. */
  error?: string | null;
  commitSha?: string | null;
}

/**
 * Deploy run states on the shared status tones, as the Deploy area shows them
 * (project-detail `runStateTone`; that feature's private state is not importable here).
 */
const RUN_STATE_TONE: Readonly<Record<string, StatusTone>> = {
  succeeded: 'success', failed: 'danger', running: 'running', queued: 'info',
  'awaiting-approval': 'info', 'waiting-for-intervention': 'info', cancelled: 'neutral',
};

function runTone(state: string): StatusTone {
  return Object.hasOwn(RUN_STATE_TONE, state) ? RUN_STATE_TONE[state] : 'neutral';
}

/** `awaiting-approval` reads as `Awaiting approval`. */
function runLabel(state: string): string {
  const words = state.replace(/-/g, ' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

const RELEASE_KNOWLEDGE_TEMPLATE = [
  '# Release',
  '',
  '## How to deploy',
  '',
  '## What to watch for',
  '',
  '## How to verify',
  '',
  '## How to roll back',
  '',
].join('\n');

/**
 * The Release manager's deploy knowledge on its member page (AGT-5140): the
 * project's `.agents/deploy/RELEASE.md`, editable through Studio's managed
 * repository write, and the project's deploy runs this member is responsible for.
 */
@Component({
  selector: 'app-release-manager-knowledge',
  standalone: true,
  imports: [DatePipe, MarkdownViewComponent, PendingButtonDirective, StatusIndicatorComponent],
  templateUrl: './release-manager-knowledge.html',
  styleUrl: './release-manager-knowledge.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ReleaseManagerKnowledgeComponent {
  private readonly http = inject(HttpClient);
  /** The project of a project placement; null for a workspace placement, which has no repository file. */
  readonly projectId = input.required<string | null>();
  readonly instanceId = input.required<string>();

  readonly knowledge = signal<ReleaseKnowledge | null>(null);
  readonly loadError = signal<string | null>(null);
  readonly deployments = signal<ResponsibleDeployRun[]>([]);
  readonly runsError = signal<string | null>(null);
  readonly draft = signal<string | null>(null);
  readonly saving = signal(false);
  readonly saveError = signal<string | null>(null);

  readonly runs = computed(() => this.deployments()
    .filter(run => run.responsibleMemberId === this.instanceId())
    .sort((a, b) => b.createdAtUtc.localeCompare(a.createdAtUtc)));

  constructor() {
    effect(() => {
      const projectId = this.projectId();
      if (projectId !== null) void this.load(projectId);
    });
  }

  private url(projectId: string): string {
    return `/api/projects/${encodeURIComponent(projectId)}/deploy`;
  }

  private async load(projectId: string): Promise<void> {
    this.knowledge.set(null);
    this.loadError.set(null);
    this.deployments.set([]);
    this.runsError.set(null);
    this.draft.set(null);
    const base = this.url(projectId);
    await Promise.all([
      firstValueFrom(this.http.get<ReleaseKnowledge>(`${base}/release-knowledge`))
        .then(value => { if (this.projectId() === projectId) this.knowledge.set(value); })
        .catch(() => { if (this.projectId() === projectId) this.loadError.set('The deploy knowledge could not be loaded.'); }),
      firstValueFrom(this.http.get<ResponsibleDeployRun[]>(`${base}/deployments`))
        .then(value => { if (this.projectId() === projectId) this.deployments.set(value ?? []); })
        .catch(() => { if (this.projectId() === projectId) this.runsError.set('The deploy runs could not be loaded.'); }),
    ]);
  }

  edit(): void {
    this.saveError.set(null);
    this.draft.set(this.knowledge()?.content ?? RELEASE_KNOWLEDGE_TEMPLATE);
  }

  cancel(): void {
    this.saveError.set(null);
    this.draft.set(null);
  }

  async save(): Promise<void> {
    const content = this.draft();
    if (content === null || this.saving()) return;
    const projectId = this.projectId();
    if (projectId === null) return;
    this.saving.set(true);
    this.saveError.set(null);
    try {
      // The loaded digest makes the server refuse a file changed since it was opened.
      const digest = this.knowledge()?.digest;
      const saved = await firstValueFrom(this.http.put<ReleaseKnowledge>(
        `${this.url(projectId)}/release-knowledge`, digest ? { content, expectedDigest: digest } : { content }));
      if (this.projectId() !== projectId) return;
      this.knowledge.set(saved);
      this.draft.set(null);
    } catch (error: unknown) {
      const body = error instanceof HttpErrorResponse ? error.error as { error?: string } | null : null;
      this.saveError.set(body?.error ?? 'The deploy knowledge could not be saved.');
    } finally {
      this.saving.set(false);
    }
  }

  readonly runTone = runTone;
  readonly runLabel = runLabel;

  setDraft(event: Event): void {
    this.draft.set((event.target as HTMLTextAreaElement).value);
  }
}
