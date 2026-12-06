import { DatePipe, DecimalPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ScenarioResult } from '../model-call-explorer.models';

@Component({
  selector: 'app-model-call-scenario',
  imports: [DatePipe, DecimalPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './model-call-scenario.component.html',
  styleUrl: '../model-call-explorer.component.scss',
})
export class ModelCallScenarioComponent {
  private readonly http = inject(HttpClient);
  readonly project = input.required<string>();
  readonly scope = input.required<Record<string, string | number>>();
  readonly linkedResponse = input<string | null>(null);
  readonly removeWaiting = signal(false);
  readonly removeRound = signal(true);
  readonly targetModel = signal('');
  readonly targetLevel = signal('');
  readonly levels = ['none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max'];
  readonly loading = signal(false);
  private readonly completed = signal<{ key: string; result: ScenarioResult } | null>(null);
  private readonly failure = signal<{ key: string; message: string } | null>(null);
  readonly request = computed(() => {
    const scope = this.scope();
    return {
      ...scope,
      ...(scope['run'] !== undefined ? { run: Number(scope['run']) } : {}),
      removeWaiting: this.removeWaiting(),
      linkedResponse: this.removeRound() ? this.linkedResponse() : null,
      targetModel: this.targetModel().trim() || null,
      targetLevel: this.targetLevel() || null,
    };
  });
  private readonly key = computed(() => JSON.stringify([this.project(), this.request()]));
  readonly result = computed(() => this.completed()?.key === this.key() ? this.completed()?.result : null);
  readonly error = computed(() => this.failure()?.key === this.key() ? this.failure()?.message : null);

  async calculate(): Promise<void> {
    const key = this.key();
    this.loading.set(true);
    this.completed.set(null);
    this.failure.set(null);
    try {
      const result = await firstValueFrom(this.http.post<ScenarioResult>(
        `/api/v1/projects/${encodeURIComponent(this.project())}/model-calls/what-if`, this.request()));
      this.completed.set({ key, result });
    } catch (error) {
      const message = error instanceof HttpErrorResponse && [400, 409].includes(error.status)
        ? error.error?.message : null;
      this.failure.set({ key, message: message ?? 'The scenario could not be calculated.' });
    } finally {
      this.loading.set(false);
    }
  }
}
