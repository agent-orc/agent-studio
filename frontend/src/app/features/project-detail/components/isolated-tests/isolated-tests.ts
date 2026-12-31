import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { AuthSessionState } from '../../../../services/auth.service';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import type { TestQuarantine } from '../../../../models/test-quarantine.model';
import { EndHoldComponent } from './end-hold/end-hold';

@Component({
  selector: 'app-isolated-tests', standalone: true,
  imports: [AppTooltipDirective, DatePipe, EndHoldComponent, LoadingSurfaceComponent, StatusIndicatorComponent],
  templateUrl: './isolated-tests.html', styleUrl: './isolated-tests.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class IsolatedTestsComponent {
  readonly projectName = input.required<string>();
  readonly openCard = output<string>();
  readonly entries = signal<TestQuarantine[]>([]);
  readonly loading = signal(false);
  readonly error = signal(false);
  /** Only an Owner ends a hold without evidence runs; the server decides as well. */
  readonly owner = inject(AuthSessionState).owner;
  readonly endedTest = signal<string | null>(null);
  private readonly http = inject(HttpClient);
  private readonly now = signal(Date.now());
  private generation = 0;
  readonly active = computed(() => this.entries().filter(entry => !entry.liftedAtUtc && !entry.resolvedOn
    && Date.parse(entry.expiresAtUtc) > this.now()));
  readonly heldCount = computed(() => this.active().filter(entry => entry.kind === 'held').length);

  constructor() {
    effect(() => this.load(this.projectName()));
    const timer = setInterval(() => { this.now.set(Date.now()); this.load(this.projectName(), false); }, 30_000);
    inject(DestroyRef).onDestroy(() => { clearInterval(timer); ++this.generation; });
  }

  load(project: string, reset = true): void {
    const generation = ++this.generation;
    if (reset) { this.entries.set([]); this.loading.set(true); this.endedTest.set(null); this.error.set(false); }
    this.http.get<TestQuarantine[]>(`/api/projects/${encodeURIComponent(project)}/test-quarantines`).subscribe({
      next: entries => {
        if (generation !== this.generation) return;
        this.entries.set(entries); this.now.set(Date.now()); this.loading.set(false); this.error.set(false);
      },
      error: () => {
        if (generation !== this.generation) return;
        this.error.set(true); this.loading.set(false);
      },
    });
  }

  holdEnded(ended: TestQuarantine): void {
    this.endedTest.set(ended.test);
    this.entries.update(entries => entries.filter(entry => entry.id !== ended.id));
    // Also drops a read that started before the hold ended and would bring the row back.
    this.load(this.projectName(), false);
  }

  endsIn(entry: TestQuarantine): string {
    const minutes = Math.max(1, Math.ceil((Date.parse(entry.expiresAtUtc) - this.now()) / 60_000));
    return minutes < 60 ? `${minutes} min` : minutes < 1440 ? `${Math.ceil(minutes / 60)} h` : `${Math.ceil(minutes / 1440)} d`;
  }
}
