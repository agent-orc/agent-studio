import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { CardWayStep } from './card-way.model';

/** The six steps from the brief until the change is live. */
@Component({
  selector: 'app-card-way',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StudioIconComponent],
  templateUrl: './card-way.html',
  styleUrl: './card-way.scss',
})
export class CardWayComponent {
  readonly steps = input.required<readonly CardWayStep[]>();
  protected readonly words = { done: 'done', now: 'now', open: 'not yet' } as const;
}
