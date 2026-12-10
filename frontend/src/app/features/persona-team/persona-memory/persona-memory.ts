import { DatePipe, DecimalPipe, TitleCasePipe } from '@angular/common';
import { HttpClient, HttpParams } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';

interface PersonaDecision {
  id: string;
  kind: string;
  title: string;
  text: string;
  links: string[];
  state: string;
  createdAtUtc: string;
  ownerDecision: { outcome: string; reason: string; actor: string | null; atUtc: string } | null;
  measuredResult: string | null;
}

interface LogEntry {
  sequence: number;
  digest: string;
  previousDigest: string | null;
  event: {
    kind: string;
    atUtc: string;
    occurrenceKey: string;
    triggers: string[];
    triggerRefs: string[];
    sourceIds: string[];
    outputIds: string[];
    memoryWrites: string[];
    model: string | null;
    state: string;
    inputTokens: number;
    outputTokens: number;
    cacheReadTokens: number;
    cacheWriteTokens: number;
  };
}

interface LogPage { entries: LogEntry[]; nextBefore: number | null }

@Component({
  selector: 'app-persona-memory',
  imports: [DatePipe, DecimalPipe, TitleCasePipe, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './persona-memory.html',
  styleUrl: './persona-memory.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PersonaMemoryComponent {
  private readonly http = inject(HttpClient);
  readonly endpoint = input.required<string>();
  readonly section = input.required<'log' | 'decisions'>();
  readonly decisions = signal<PersonaDecision[] | null>(null);
  readonly log = signal<LogPage | null>(null);
  readonly unavailable = signal(false);
  readonly retry = signal(0);
  readonly before = signal<number | null>(null);

  constructor() {
    effect(onCleanup => {
      const section = this.section();
      const endpoint = this.endpoint() + '/' + section;
      this.retry();
      this.unavailable.set(false);
      this.decisions.set(null);
      this.log.set(null);
      const error = () => this.unavailable.set(true);
      if (section === 'decisions') {
        const request = this.http.get<PersonaDecision[]>(endpoint).subscribe({
          next: rows => this.decisions.set(rows), error,
        });
        onCleanup(() => request.unsubscribe());
      } else {
        const before = this.before();
        const params = before === null ? new HttpParams() : new HttpParams().set('before', before);
        const request = this.http.get<LogPage>(endpoint, { params }).subscribe({
          next: page => this.log.set(page), error,
        });
        onCleanup(() => request.unsubscribe());
      }
    });
  }

  retryLoad(): void { this.retry.update(value => value + 1); }

  label(value: string): string {
    return value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
  }
}
