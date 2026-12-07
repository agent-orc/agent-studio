import { ChangeDetectionStrategy, Component, Directive } from '@angular/core';

@Directive({ selector: '[appHost]' })
export class HostDirective {}

@Component({
  selector: 'app-inputs-metadata',
  templateUrl: './a.html',
  inputs: ['first', 'second: renamed'],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class InputsMetadataComponent {}

@Component({
  selector: 'app-host-directives',
  templateUrl: './a.html',
  hostDirectives: [{ directive: HostDirective, inputs: ['appHost: hostValue'], outputs: ['changed: hostChanged'] }],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HostDirectivesComponent {}
