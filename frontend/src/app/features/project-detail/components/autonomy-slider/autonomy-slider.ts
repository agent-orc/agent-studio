import { ChangeDetectionStrategy, Component, OnInit, computed, inject, input, signal } from '@angular/core';
import { SettingRowComponent } from '@studio/ui/components/setting-row/setting-row.component';
import { FormsModule } from '@angular/forms';
import { TaskService } from '../../../../services/task.service';

import { AUTONOMY_STOPS } from '../../../../models/autonomy-stops';

/**
 * ADR-0026: per-project orchestrator-prep autonomy slider. Persists to
 * `/api/projects/{name}/autonomy` on every change. The next pickup tick
 * honours the new value; in-flight prep iterations finish under the old
 * value (no mid-iteration policy switch).
 */
@Component({
  selector: 'app-autonomy-slider',
  standalone: true,
  imports: [SettingRowComponent, FormsModule],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './autonomy-slider.html',
  styleUrl: './autonomy-slider.scss'
})
export class AutonomySliderComponent implements OnInit {
  readonly projectName = input.required<string>();
  readonly stops = AUTONOMY_STOPS;

  private readonly jobService = inject(TaskService);

  readonly level = signal<number>(2);

  readonly currentStop = computed(() => AUTONOMY_STOPS[this.level()] ?? AUTONOMY_STOPS[2]);

  ngOnInit() {
    this.jobService.getProjectAutonomyLevel(this.projectName()).subscribe({
      next: (resp) => this.level.set(this.clamp(resp?.level ?? 2)),
      error: () => { /* keep default; backend may be older */ }
    });
  }

  onChange(value: number) {
    const clamped = this.clamp(Number(value));
    if (clamped === this.level()) return;
    this.level.set(clamped);
    this.jobService.setProjectAutonomyLevel(this.projectName(), clamped).subscribe({
      error: () => { /* roll back not strictly needed; the next read will reconcile */ }
    });
  }

  private clamp(n: number) {
    if (Number.isNaN(n)) return 2;
    return Math.max(0, Math.min(4, Math.round(n)));
  }
}
