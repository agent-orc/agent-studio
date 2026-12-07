import { ChangeDetectionStrategy, Component, Directive } from '@angular/core';

@Component({ selector: 'sui-button', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class SuiButtonComponent {}

@Component({ selector: 'app-legacy', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class LegacyComponent {}

@Component({ selector: 'mockup-card', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class MockupCardComponent {}

@Directive({ selector: '[cacFocus]' })
export class CacFocusDirective {}

@Directive({ selector: '[suiTooltip]' })
export class SuiTooltipDirective {}

@Directive({ selector: '[mockupThing]' })
export class MockupThingDirective {}
