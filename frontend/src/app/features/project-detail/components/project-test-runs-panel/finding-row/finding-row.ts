import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { FullCheckApi } from '../full-check-api';
import type { Finding } from '../full-checks';

@Component({
  selector: 'app-finding-row',
  imports: [AppTooltipDirective, DatePipe, StatusIndicatorComponent, PendingButtonDirective],
  templateUrl: './finding-row.html',
  styleUrl: './finding-row.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class FindingRowComponent {
  private readonly api = inject(FullCheckApi);
  private readonly destroy = inject(DestroyRef);
  readonly project = input.required<string>();
  readonly item = input.required<Finding>();
  readonly write = input(false);
  readonly mute = input(false);
  readonly changed = output<void>();
  readonly history = output<void>();
  readonly check = output<void>();
  readonly draft = signal<string | null>(null);
  readonly pending = signal('');
  readonly error = signal('');

  act(action: 'take' | 'cause' | 'card' | 'mute'): void {
    if (this.pending() || !this.item().open) return;
    if (action === 'mute' ? !this.mute() || !this.item().card || this.item().mutedUntil : !this.write()) return;
    const cause = this.draft()?.trim() ?? '';
    if (action === 'cause' && !cause) return;
    this.error.set('');
    this.pending.set(action);
    this.api.update(this.project(), this.item(), action, action === 'cause' ? cause : '')
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: () => {
          if (action === 'cause') this.draft.set(null);
          this.pending.set('');
          this.changed.emit();
        },
        error: err => {
          this.pending.set('');
          this.error.set(err?.error?.error ?? 'Studio could not save this change. Try again.');
        },
      });
  }
}
