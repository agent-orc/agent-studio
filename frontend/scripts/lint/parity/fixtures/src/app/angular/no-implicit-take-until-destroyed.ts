import { ChangeDetectionStrategy, Component, DestroyRef, inject } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { interval } from 'rxjs';

@Component({ selector: 'app-take-until', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class TakeUntilComponent {
  private readonly destroyRef = inject(DestroyRef);
  readonly field = interval(1000).pipe(takeUntilDestroyed());

  constructor() {
    interval(1000).pipe(takeUntilDestroyed()).subscribe();
  }

  start(): void {
    interval(1000).pipe(takeUntilDestroyed()).subscribe();
    interval(1000).pipe(takeUntilDestroyed(this.destroyRef)).subscribe();
  }
}

export const provider = { provide: 'TICKS', useFactory: () => interval(1000).pipe(takeUntilDestroyed()) };

export function outside(): void {
  interval(1000).pipe(takeUntilDestroyed()).subscribe();
}
