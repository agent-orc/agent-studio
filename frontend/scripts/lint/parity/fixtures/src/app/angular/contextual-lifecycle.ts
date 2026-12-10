import { Injectable, NgModule, OnDestroy, Pipe, PipeTransform } from '@angular/core';

@Injectable({ providedIn: 'root' })
export class LifecycleService implements OnDestroy {
  ngOnInit(): void {
    console.log('never called');
  }

  ngOnDestroy(): void {
    console.log('called');
  }
}

@Pipe({ name: 'shout' })
export class ShoutPipe implements PipeTransform {
  transform(value: string): string {
    return value.toUpperCase();
  }

  ngAfterViewInit(): void {
    console.log('never called');
  }
}

@NgModule({})
export class LegacyModule {
  ngDoBootstrap(): void {
    console.log('called');
  }

  ngOnChanges(): void {
    console.log('never called');
  }
}
