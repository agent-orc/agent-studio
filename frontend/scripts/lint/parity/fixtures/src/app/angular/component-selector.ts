import { ChangeDetectionStrategy, Component, ViewEncapsulation } from '@angular/core';

@Component({ selector: 'app-good-name', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class GoodNameComponent {}

@Component({ selector: 'mockup-good-name', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class MockupNameComponent {}

@Component({ selector: 'foo-bad-prefix', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class BadPrefixComponent {}

@Component({ selector: 'appCamelName', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class CamelNameComponent {}

@Component({ selector: '[appAttribute]', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class AttributeComponent {}

@Component({ selector: 'app', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class PrefixOnlyComponent {}

@Component({ selector: 'Wrong_Style', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class WrongStyleComponent {}

@Component({
  selector: 'app-shadow',
  templateUrl: './a.html',
  encapsulation: ViewEncapsulation.ShadowDom,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ShadowComponent {}

// eslint-disable-next-line @angular-eslint/component-selector -- a native host element
@Component({ selector: 'section', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class SectionComponent {}

// eslint-disable-next-line @angular-eslint/component-selector -- unused: the selector is valid
@Component({ selector: 'app-valid', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class ValidComponent {}
