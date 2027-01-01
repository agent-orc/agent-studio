import { DestroyRef, inject, signal, type Signal } from '@angular/core';

/**
 * The resolved Studio theme as the theme service reflects it on the document
 * root (`data-studio-theme`). The reader frames follow it without importing
 * the shell feature. Call in an injection context.
 */
export function rootColorScheme(): Signal<'light' | 'dark'> {
  const root = globalThis.document?.documentElement;
  const read = (): 'light' | 'dark' => root?.dataset['studioTheme'] === 'dark' ? 'dark' : 'light';
  const scheme = signal(read());
  if (!root || typeof MutationObserver === 'undefined') return scheme.asReadonly();
  const observer = new MutationObserver(() => scheme.set(read()));
  observer.observe(root, { attributes: true, attributeFilter: ['data-studio-theme'] });
  inject(DestroyRef).onDestroy(() => observer.disconnect());
  return scheme.asReadonly();
}
