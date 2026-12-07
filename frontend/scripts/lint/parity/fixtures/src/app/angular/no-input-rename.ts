import { ChangeDetectionStrategy, Component, Directive, Input, input } from '@angular/core';

@Component({ selector: 'app-input-rename', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class InputRenameComponent {
  @Input('label') title = '';
  @Input('title') sameName = '';
  @Input() plain = '';
  @Input('aria-label') ariaLabel = '';
  readonly value = input('', { alias: 'current' });
  readonly required = input.required<string>({ alias: 'needed' });
  readonly unaliased = input('');
}

@Directive({ selector: '[appTooltip]' })
export class TooltipDirective {
  @Input('appTooltip') text = '';
  @Input('appTooltipPosition') position = '';
}
