import { ChangeDetectionStrategy, Component, OnDestroy, OnInit } from '@angular/core';

@Component({ selector: 'app-empty-lifecycle', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class EmptyLifecycleComponent implements OnInit, OnDestroy {
  ngOnInit(): void {}

  ngOnDestroy(): void {
    console.log('not empty');
  }
}
