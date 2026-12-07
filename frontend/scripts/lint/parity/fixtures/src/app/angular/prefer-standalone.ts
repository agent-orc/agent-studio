import { ChangeDetectionStrategy, Component, Directive, Pipe, PipeTransform } from '@angular/core';

@Component({ selector: 'app-not-standalone', templateUrl: './a.html', standalone: false, changeDetection: ChangeDetectionStrategy.OnPush })
export class NotStandaloneComponent {}

@Component({ selector: 'app-standalone', templateUrl: './a.html', standalone: true, changeDetection: ChangeDetectionStrategy.OnPush })
export class StandaloneComponent {}

@Directive({ selector: '[appNotStandalone]', standalone: false })
export class NotStandaloneDirective {}

@Pipe({ name: 'notStandalone', standalone: false })
export class NotStandalonePipe implements PipeTransform {
  transform(value: string): string {
    return value;
  }
}
