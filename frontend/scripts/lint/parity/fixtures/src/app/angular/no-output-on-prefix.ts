import { ChangeDetectionStrategy, Component, EventEmitter, Output, output } from '@angular/core';

@Component({ selector: 'app-output-on', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class OutputOnComponent {
  @Output() readonly onSave = new EventEmitter<void>();
  readonly onChange = output<string>();
  readonly online = output<boolean>();
  readonly saved = output<void>();
}
