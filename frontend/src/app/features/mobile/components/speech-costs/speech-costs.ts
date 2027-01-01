import { CurrencyPipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';

/** `GET /api/workspace/speech`: one limit for every sound of the workspace. The amount is a calculation, not a bill. */
interface SpeechBudget {
  readonly monthlyLimitUsd: number;
  readonly usedUsd: number;
}

/** What the sound of this month costs. Only the Owner may read it, so only their menu shows it. */
@Component({
  selector: 'app-mobile-speech-costs',
  imports: [CurrencyPipe],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './speech-costs.html',
})
export class SpeechCostsComponent {
  protected readonly budget = signal<SpeechBudget | null>(null);
  protected readonly state = signal<'loading' | 'ready' | 'failed'>('loading');
  protected readonly reached = computed(() => {
    const budget = this.budget();
    return !!budget && budget.usedUsd >= budget.monthlyLimitUsd;
  });
  protected readonly percent = computed(() => {
    const budget = this.budget();
    return !budget ? 0 : this.reached() ? 100 : budget.usedUsd / budget.monthlyLimitUsd * 100;
  });

  constructor() {
    inject(HttpClient).get<SpeechBudget>('/api/workspace/speech').subscribe({
      next: budget => {
        const known = typeof budget?.usedUsd === 'number' && typeof budget.monthlyLimitUsd === 'number';
        this.budget.set(known ? budget : null);
        this.state.set(known ? 'ready' : 'failed');
      },
      error: () => this.state.set('failed'),
    });
  }
}
