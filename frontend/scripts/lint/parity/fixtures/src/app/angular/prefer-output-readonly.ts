import { ChangeDetectionStrategy, Component, EventEmitter, Output, OutputEmitterRef, OutputRef, output } from '@angular/core';
import { outputFromObservable } from '@angular/core/rxjs-interop';
import { of } from 'rxjs';

@Component({ selector: 'app-output-readonly', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class OutputReadonlyComponent {
  @Output() legacy = new EventEmitter<void>();
  @Output() readonly legacyReadonly = new EventEmitter<void>();
  modern = output<void>();
  readonly modernReadonly = output<void>();
  typed: OutputEmitterRef<string> = output<string>();
  observed = outputFromObservable(of(1));
  observedTyped!: OutputRef<number>;
}
