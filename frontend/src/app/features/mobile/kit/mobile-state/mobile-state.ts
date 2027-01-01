import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';

type MobileStateKind = 'loading' | 'empty' | 'error' | 'offline';

const DEFAULT_MESSAGES: Readonly<Record<MobileStateKind, string>> = {
  loading: 'Loading',
  empty: 'Nothing here yet.',
  error: 'This page could not be loaded.',
  offline: 'You are offline.',
};

/**
 * The states of a phone page before or instead of its content: a loading
 * skeleton, an empty text, an error with "Try again", and "You are offline".
 */
@Component({
  selector: 'app-mobile-state',
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './mobile-state.html',
  styleUrl: './mobile-state.scss',
})
export class MobileStateComponent {
  readonly kind = input.required<MobileStateKind>();
  /** Replaces the default sentence of the state. */
  readonly message = input<string | null>(null);
  /** Error and offline offer "Try again". */
  readonly retry = output<void>();

  protected text(): string {
    return this.message() ?? DEFAULT_MESSAGES[this.kind()];
  }
}
