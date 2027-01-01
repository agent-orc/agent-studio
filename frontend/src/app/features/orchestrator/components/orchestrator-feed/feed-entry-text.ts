import { Injectable, inject, signal, untracked } from '@angular/core';
import { TaskService } from '../../../../services/task.service';
import type { OrchestratorLogEntry } from '../../models/orchestrator.model';

export interface FeedEntryText {
  readonly summary: string;
  readonly reasoning?: string | null;
}

/**
 * Full texts of the entries the reader opened. The list shortens long texts
 * (AGT-5413); an opened entry keeps its shortened text until the full one is
 * here, and after a failure.
 */
@Injectable()
export class FeedEntryTextLoader {
  private readonly tasks = inject(TaskService);
  private readonly texts = signal<ReadonlyMap<string, FeedEntryText>>(new Map());
  private readonly failures = signal<ReadonlySet<string>>(new Set());
  private readonly pending = new Set<string>();

  text(entry: OrchestratorLogEntry): FeedEntryText {
    return this.texts().get(textKey(entry)) ?? entry;
  }

  failed(entry: OrchestratorLogEntry): boolean {
    return this.failures().has(textKey(entry));
  }

  /**
   * Loads the full text of the entry in the detail pane once. Opening the
   * entry again repeats a failed request. An effect may call this: only its
   * own selection decides when it runs again.
   */
  open(entry: OrchestratorLogEntry | null): void {
    if (!entry?.truncated) return;
    const key = textKey(entry);
    if (this.pending.has(key) || untracked(this.texts).has(key)) return;
    this.pending.add(key);
    this.tasks.getOrchestratorFeedEntry(entry).subscribe({
      next: ({ summary, reasoning }) => {
        this.pending.delete(key);
        this.texts.update(texts => new Map(texts).set(key, { summary, reasoning }));
        this.failures.update(failures => new Set([...failures].filter(item => item !== key)));
      },
      error: () => {
        this.pending.delete(key);
        this.failures.update(failures => new Set(failures).add(key));
      },
    });
  }
}

function textKey(entry: OrchestratorLogEntry): string {
  return [entry.project, entry.ts, entry.topic, entry.textId].join('\u0000');
}
