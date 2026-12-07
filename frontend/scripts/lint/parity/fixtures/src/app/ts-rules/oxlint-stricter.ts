// Patterns where Oxlint reports and ESLint does not (see known-differences.json).
export function clickFirst(host: HTMLElement | null): void {
  (host?.querySelector('button') as HTMLButtonElement).click();
  host?.querySelector<HTMLButtonElement>('button')?.click();
}

export class Guard<T> {
  static isRow<T>(_guard: Guard<T>, context: unknown): context is { $implicit: T } {
    return true;
  }
}
