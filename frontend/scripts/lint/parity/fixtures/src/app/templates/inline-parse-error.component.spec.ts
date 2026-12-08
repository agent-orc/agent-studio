/* eslint-disable @angular-eslint/component-max-inline-declarations */
import { ChangeDetectionStrategy, Component } from '@angular/core';

@Component({
  selector: 'app-inline-broken',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<div>
    </span>`,
})
export class InlineBrokenHostComponent {}
