import { ChangeDetectionStrategy, Component, OnDestroy, OnInit } from '@angular/core';

@Component({ selector: 'app-async-lifecycle', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class AsyncLifecycleComponent implements OnInit, OnDestroy {
  async ngOnInit(): Promise<void> {
    await Promise.resolve();
  }

  ngOnDestroy(): void {
    console.log('sync is fine');
  }

  async load(): Promise<void> {
    await Promise.resolve();
  }
}
