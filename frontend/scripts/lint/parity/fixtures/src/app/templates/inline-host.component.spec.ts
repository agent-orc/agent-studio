/* eslint-disable @angular-eslint/component-max-inline-declarations */
import { ChangeDetectionStrategy, Component } from '@angular/core';

@Component({
  selector: 'app-inline-single',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: '<img src="a.png"><button type="button"></button>',
})
export class InlineSingleHostComponent {}

@Component({
  selector: 'app-inline-multi',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <img src="a.png" alt="ok">
    <marquee>Moving</marquee>
    <!-- eslint-disable-next-line @angular-eslint/template/alt-text -->
    <p>{{ count == 1 }}</p>
  `,
})
export class InlineMultiHostComponent {
  count = 0;
}

@Component({
  selector: 'app-external',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './alt-text.html',
})
export class ExternalHostComponent {}
