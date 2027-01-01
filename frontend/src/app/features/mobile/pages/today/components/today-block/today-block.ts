import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

/** What a block of Today shows instead of its content, or below content that could not be refreshed. */
@Component({
  selector: 'app-today-block',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './today-block.html',
  styleUrl: './today-block.scss',
})
export class TodayBlockComponent {
  /** The block has nothing to show; it loads, or it failed. */
  readonly state = input.required<'loading' | 'failed' | 'ready'>();
  readonly failure = input.required<string>();
  /** Age of the shown content when it could not be refreshed. */
  readonly oldAge = input<string | null>(null);
  readonly retry = output<void>();
}
