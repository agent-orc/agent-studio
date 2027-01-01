import { Injectable, computed, effect, inject, signal, untracked } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { TaskService, type TeamQuestion, type TeamQuestionCommand } from '../../../../services/task.service';
import { serverErrorMessage } from '../../../../utils/server-error-message';
import { clearVisibleInterval, setVisibleInterval } from '../../../../utils/visible-interval';

/** The server keeps answering while the page is closed. A new visit reads its latest snapshot. */
@Injectable()
export class RoundTeamQuestions {
  private readonly tasks = inject(TaskService);
  private chat: string | null = null;
  private generation = 0;
  readonly reading = signal(false);
  readonly question = signal<TeamQuestion | null>(null);
  readonly pending = signal<TeamQuestionCommand | null>(null);
  readonly busy = computed(() => this.pending() !== null);
  readonly restoring = computed(() => this.reading() && !this.question() && !this.busy());
  readonly error = signal('');

  watch(chat: () => string | null): void {
    effect(onCleanup => {
      this.chat = chat();
      this.generation++;
      this.question.set(null);
      this.pending.set(null);
      this.reading.set(false);
      this.error.set('');
      if (!this.chat) return;
      untracked(() => this.refresh());
      const timer = setVisibleInterval(() => {
        if (this.question()?.running) this.refresh();
      }, 1_000);
      onCleanup(() => {
        this.generation++;
        clearVisibleInterval(timer);
      });
    });
  }

  refresh(): void {
    if (!this.reading()) void this.update();
  }

  send(body: TeamQuestionCommand, sent?: () => void): void {
    if (!this.busy() && !this.restoring()) void this.update(body, sent);
  }

  private async update(body?: TeamQuestionCommand, sent?: () => void): Promise<void> {
    if (!this.chat) return;
    const generation = ++this.generation;
    this.reading.set(true);
    this.pending.set(body ?? null);
    if (body) this.error.set('');
    try {
      const result = await firstValueFrom(this.tasks.morningTeamQuestion(this.chat, body));
      if (generation !== this.generation) return;
      this.question.set(result.question ?? null);
      this.error.set('');
      if (body && result.question) sent?.();
    } catch (error) {
      if (generation === this.generation) {
        this.error.set(serverErrorMessage(error, body ? 'The chat could not take the request.' : 'The team answers could not be read.'));
      }
    } finally {
      if (generation === this.generation) {
        this.reading.set(false);
        this.pending.set(null);
      }
    }
  }
}
