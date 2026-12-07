import { ChangeDetectionStrategy, Component, ElementRef, ViewChild, viewChild } from '@angular/core';

@Component({
  selector: 'app-queries',
  templateUrl: './a.html',
  queries: { panel: new ViewChild('panel') },
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QueriesComponent {
  readonly panel = viewChild<ElementRef>('panel');
}
