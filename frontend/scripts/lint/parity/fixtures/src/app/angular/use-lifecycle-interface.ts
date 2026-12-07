import { ChangeDetectionStrategy, Component, OnInit } from '@angular/core';
import * as core from '@angular/core';

export class BaseComponent {
  ngOnDestroy(): void {
    console.log('base');
  }
}

@Component({ selector: 'app-lifecycle-interface', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class LifecycleInterfaceComponent extends BaseComponent implements OnInit, core.AfterViewInit {
  ngOnInit(): void {
    console.log('declared');
  }

  ngAfterViewInit(): void {
    console.log('declared through a namespace');
  }

  ngDoCheck(): void {
    console.log('missing interface');
  }

  override ngOnDestroy(): void {
    console.log('override');
  }
}
