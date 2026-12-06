import { computed, inject, Injectable, signal } from '@angular/core';
import { AuthSessionState } from '../../../../services/auth.service';

interface SavedScope { name: string; scope: string }

@Injectable()
export class ModelCallSavedScopes {
  private readonly auth = inject(AuthSessionState);
  private readonly key = computed(() => 'studio.model-call-scopes.v1/' + (this.auth.status()?.user?.id ?? 'local'));
  private readonly revision = signal(0);
  readonly name = signal('');
  readonly message = signal('');
  readonly entries = computed((): SavedScope[] => {
    this.revision();
    try {
      const data: unknown = JSON.parse(localStorage.getItem(this.key()) ?? '[]');
      return Array.isArray(data) ? data.filter(row => typeof row?.name === 'string' && typeof row?.scope === 'string').slice(0, 12) : [];
    } catch {
      return [];
    }
  });

  save(scope: string): void {
    const name = this.name().trim();
    if (!name) return;
    this.persist([{ name, scope }, ...this.entries().filter(item => item.name !== name)].slice(0, 12),
      'Scope saved in this browser.');
  }

  remove(name: string): void {
    this.persist(this.entries().filter(item => item.name !== name), 'Saved scope removed.');
  }

  private persist(entries: SavedScope[], message: string): void {
    try {
      localStorage.setItem(this.key(), JSON.stringify(entries));
      this.revision.update(value => value + 1);
      this.message.set(message);
    } catch {
      this.message.set('Saved scopes could not be updated in this browser.');
    }
  }
}
