import { ChangeDetectionStrategy, Component, Inject, Injectable, InjectionToken, inject } from '@angular/core';

export const TOKEN = new InjectionToken<string>('token');

@Injectable({ providedIn: 'root' })
export class DataService {
  readonly token = inject(TOKEN);
}

@Component({ selector: 'app-prefer-inject', templateUrl: './a.html', changeDetection: ChangeDetectionStrategy.OnPush })
export class PreferInjectComponent {
  constructor(
    private readonly data: DataService,
    @Inject(TOKEN) token: string,
    plain: DataService,
    label: string,
  ) {
    console.log(this.data, token, plain, label);
  }
}

export class PlainClass {
  constructor(private readonly data: DataService) {}
}
