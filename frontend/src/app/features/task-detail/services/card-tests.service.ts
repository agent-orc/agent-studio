import { Injectable, inject, signal } from '@angular/core';
import type { Subscription } from 'rxjs';
import type { CardTestsView } from '../../../models/card-tests.model';
import { TaskService } from '../../../services/task.service';

/**
 * The tests of the open card (AGT-5863), shared by the Tests tab and its count.
 * Provided by the card page, so it ends with it.
 */
@Injectable()
export class CardTestsService {
  private readonly tasks = inject(TaskService);
  private readonly shown = signal<CardTestsView | null>(null);
  private readonly failed = signal(false);
  private request: Subscription | null = null;
  private card = '';
  private revision = '';

  readonly view = this.shown.asReadonly();
  readonly error = this.failed.asReadonly();

  /**
   * Reads the card when it or its `revision` changed. A refresh of the same card
   * keeps the rows until the reply; another card clears them.
   */
  load(id: string, project: string, revision: string): void {
    const card = `${project}\0${id}`;
    if (card === this.card && revision === this.revision) return;
    if (card !== this.card) this.shown.set(null);
    this.card = card;
    this.revision = revision;
    this.failed.set(false);
    this.request?.unsubscribe();
    this.request = this.tasks.getCardTests(id, project).subscribe({
      next: view => this.shown.set(view),
      error: () => this.failed.set(true),
    });
  }

  /** Forgets the card, so nothing of it stays on the next one. */
  clear(): void {
    this.request?.unsubscribe();
    this.card = this.revision = '';
    this.shown.set(null);
    this.failed.set(false);
  }

  retry(id: string, project: string): void {
    const revision = this.revision;
    this.revision = '';
    this.load(id, project, revision || 'retry');
  }
}
