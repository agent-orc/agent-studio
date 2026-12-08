import { Directive } from '@angular/core';

@Directive({ selector: '[appGood]' })
export class GoodDirective {}

@Directive({ selector: '[fooBad]' })
export class BadPrefixDirective {}

@Directive({ selector: '[app-kebab]' })
export class KebabDirective {}

@Directive({ selector: 'app-element' })
export class ElementDirective {}

@Directive({ selector: '[app]' })
export class PrefixOnlyDirective {}

@Directive({ selector: '[sui-other]' })
export class OtherLibraryDirective {}
