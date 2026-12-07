import { ChangeDetectionStrategy, Component } from '@angular/core';

// Violation: inline template and styles exceed the limit of zero lines.
@Component({
  selector: 'app-inline-host',
  template: `
    <p>Inline</p>
  `,
  styles: [':host { display: block; }'],
  animations: [
    'fade',
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class InlineHostComponent {}

// Allowed: external template and styles.
@Component({
  selector: 'app-external-host',
  templateUrl: './external-host.html',
  styleUrl: './external-host.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ExternalHostComponent {}

// Suppressed with a directive.
// eslint-disable-next-line @angular-eslint/component-max-inline-declarations
@Component({ selector: 'app-suppressed-host', template: '<b>ok</b>', changeDetection: ChangeDetectionStrategy.OnPush })
export class SuppressedHostComponent {}
