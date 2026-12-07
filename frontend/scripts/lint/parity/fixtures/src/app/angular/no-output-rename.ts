import { ChangeDetectionStrategy, Component, Directive, EventEmitter, Output, output } from '@angular/core';

@Component({ selector: 'app-output-rename', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class OutputRenameComponent {
  @Output('saved') readonly done = new EventEmitter<void>();
  readonly closed = output<void>({ alias: 'dismissed' });
  readonly opened = output<void>();
}

@Directive({ selector: '[appResize]' })
export class ResizeDirective {
  @Output('appResize') readonly resized = new EventEmitter<number>();
}
