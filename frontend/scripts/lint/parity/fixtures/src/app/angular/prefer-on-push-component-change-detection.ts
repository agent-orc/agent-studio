import { ChangeDetectionStrategy, Component } from '@angular/core';

@Component({ selector: 'app-on-push', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class OnPushComponent {}

@Component({ selector: 'app-default', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.Default })
export class DefaultComponent {}

@Component({ selector: 'app-missing', templateUrl: './a.html' })
export class MissingComponent {}

@Component({ selector: 'app-undefined', templateUrl: './a.html', changeDetection: undefined })
export class UndefinedComponent {}
