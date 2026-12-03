import { DecimalPipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { catchError, EMPTY, exhaustMap, timer } from 'rxjs';

interface TaskServerCpuStatus {
  hostId: string;
  service: 'task-server';
  hostCores: number | null;
  hostCpuPercent: number | null;
  coresUsed: number | null;
  meanCores: number | null;
  sampleAgeSeconds: number | null;
  sampleState: 'missing' | 'warming' | 'fresh' | 'stale';
  git: { completedSpawns: number; slowSpawns: number } | null;
  incident: { openedAt: string } | null;
}

@Component({
  selector: 'app-task-server-cpu',
  standalone: true,
  imports: [DecimalPipe, StatusIndicatorComponent],
  templateUrl: './task-server-cpu.html',
  styleUrl: './task-server-cpu.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class TaskServerCpuComponent {
  private readonly http = inject(HttpClient);
  readonly status = signal<TaskServerCpuStatus | null>(null);
  readonly error = signal(false);
  readonly sampleLabels = {
    missing: 'CPU sample unavailable',
    warming: 'Waiting for a CPU delta',
    fresh: 'CPU sample available',
    stale: 'CPU sample stale',
  };

  constructor() {
    timer(0, 15_000).pipe(
      exhaustMap(() => this.http.get<TaskServerCpuStatus>('/api/operator/task-server-cpu').pipe(
        catchError((error: HttpErrorResponse) => {
          const unavailable = [401, 403, 404].includes(error.status);
          if (unavailable) this.status.set(null);
          this.error.set(!unavailable);
          return EMPTY;
        }),
      )),
      takeUntilDestroyed(),
    ).subscribe(value => {
      this.status.set(value?.service === 'task-server' ? value : null);
      this.error.set(false);
    });
  }
}
