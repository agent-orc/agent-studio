import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import type { TaskArtifact, TaskArtifactKind, TaskInfo, TaskPromptHistoryEntry, TaskTitleHistoryEntry } from '../../../../../models/task.model';
import { laneName, laneTone as laneToneFor } from '../../../../../models/lane-presentation';
import { resolveProtocolImageSrc } from '../../protocol-pane/protocol-image-resolver';
import { FilesPaneComponent } from '../files-pane/files-pane.component';

/**
 * The Docs tab of the Brief pane: the task's meta line, its title history,
 * every document of the job folder with prompt.md editing and attachments,
 * and the read-only task extensions written by Extend mode.
 */
@Component({
  selector: 'app-docs-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FilesPaneComponent, MarkdownViewComponent],
  templateUrl: './docs-tab.component.html',
  styleUrl: './docs-tab.component.scss',
})
export class DocsTabComponent {
  readonly job = input<TaskInfo | null>(null);
  readonly briefFirst = input(false);
  readonly markdown = input<string>('');
  readonly history = input<TaskPromptHistoryEntry[]>([]);
  readonly titleHistory = input<TaskTitleHistoryEntry[]>([]);
  readonly artifacts = input<TaskArtifact[]>([]);
  readonly active = input(false);
  readonly jobId = input<string | null>(null);
  readonly archived = input(false);
  readonly watchPath = input<string | null>(null);
  readonly isRunning = input(false);
  readonly focusRequest = input<{ kind?: TaskArtifactKind; fileName?: string; requestId: number } | null>(null);
  readonly documentRequested = output<string>();
  readonly save = output<string>();

  /** Resolver for prompt-history image refs (`attachments/foo.png` -> job-folder API URL). */
  readonly imageResolver = computed<(src: string) => string>(() => {
    const jobId = this.jobId();
    const watchPath = this.watchPath();
    return (src: string) => resolveProtocolImageSrc(src, jobId, watchPath);
  });

  formatTime(iso: string): string {
    if (!iso) return '';
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return iso;
    return d.toLocaleString('en-US');
  }

  /** "created Xh ago" / "Xm ago" / "Xd ago" relative-time rendering for the meta strip. */
  formatRelativeTime(iso: string): string {
    if (!iso) return '';
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return iso;
    const minutes = Math.round((Date.now() - d.getTime()) / 60_000);
    if (minutes < 1) return 'just now';
    if (minutes < 60) return `${minutes}m ago`;
    const hours = Math.round(minutes / 60);
    if (hours < 24) return `${hours}h ago`;
    const days = Math.round(hours / 24);
    if (days < 30) return `${days}d ago`;
    const months = Math.round(days / 30);
    if (months < 12) return `${months}mo ago`;
    return `${Math.round(months / 12)}y ago`;
  }

  /** Lane display name for the meta chip (AGT-2715). */
  laneLabel(state: string): string {
    return laneName(state);
  }

  /** Lane tone key for the same chip, so its colour matches every other surface. */
  laneTone(state: string): string {
    return laneToneFor(state);
  }
}
