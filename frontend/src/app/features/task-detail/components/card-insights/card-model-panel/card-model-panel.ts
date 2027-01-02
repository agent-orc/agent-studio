import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

/** Model and level of the next attempt; the button opens the existing choice. */
@Component({
  selector: 'app-card-model-panel',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './card-model-panel.html',
  styleUrl: './card-model-panel.scss',
})
export class CardModelPanelComponent {
  readonly model = input<string | null>(null);
  readonly level = input<string | null>(null);
  readonly disabled = input(false);
  readonly changeModel = output<void>();
}
