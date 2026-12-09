import { ChangeDetectionStrategy, Component, EventEmitter, Output, output } from '@angular/core';

@Component({ selector: 'app-output-native', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class OutputNativeComponent {
  @Output() readonly click = new EventEmitter<void>();
  @Output('change') readonly valueChanged = new EventEmitter<string>();
  readonly focus = output<void>();
  readonly saved = output<void>();
}
