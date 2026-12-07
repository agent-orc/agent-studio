import { ChangeDetectionStrategy, Component, Directive } from '@angular/core';

@Directive({ selector: '[appEmitter]', outputs: ['changed'] })
export class EmitterDirective {}

@Component({
  selector: 'app-outputs-host',
  templateUrl: './a.html',
  hostDirectives: [{ directive: EmitterDirective, outputs: ['changed'] }],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OutputsHostComponent {}
