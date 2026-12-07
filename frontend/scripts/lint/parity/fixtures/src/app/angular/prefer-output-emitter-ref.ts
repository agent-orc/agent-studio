import { ChangeDetectionStrategy, Component, EventEmitter, Output, output } from '@angular/core';

@Component({ selector: 'app-emitter-ref', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class EmitterRefComponent {
  @Output() readonly legacy = new EventEmitter<void>();
  readonly modern = output<void>();
}
