import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import type { ProductStateValue } from '@studio/ui';
import { Subscription, catchError, of } from 'rxjs';
import { ProductStateService } from '../../../../services/product-state.service';
import { wikiRepoPath } from './wiki-stewardship';

/**
 * Product state of every Wiki page (AGT-4786), read with one
 * `ProductStateService.read` per set of pages and keyed by repository path
 * (`docs/<page>`). The service splits a Wiki of about a thousand pages into
 * requests below the server's request-line and subject limits. A soft tree refresh or a reorder with the same pages keeps the states;
 * a warming or failed answer is read again with the next tree.
 */
@Injectable()
export class WikiPageStatesService {
  private readonly api = inject(ProductStateService);
  private key: string | null = null;
  private subscription: Subscription | null = null;

  readonly states = signal<ReadonlyMap<string, ProductStateValue>>(new Map());

  constructor() {
    inject(DestroyRef).onDestroy(() => this.subscription?.unsubscribe());
  }

  load(project: string, relPaths: readonly string[]): void {
    const paths = relPaths.map(wikiRepoPath);
    const key = `${project}\n${[...paths].sort().join('\n')}`;
    if (!project || !paths.length || key === this.key) return;
    if (!this.key?.startsWith(`${project}\n`)) this.states.set(new Map());
    this.key = key;
    this.subscription?.unsubscribe();
    this.subscription = this.api.read(project, { paths })
      .pipe(catchError(() => of(null)))
      .subscribe(response => {
        if (!response || response.availability === 'warming') this.key = null;
        if (response) this.states.set(new Map(response.paths.map(entry => [entry.subject, entry])));
      });
  }

  stateOf(relPath: string | null | undefined): ProductStateValue | null {
    return relPath ? this.states().get(wikiRepoPath(relPath)) ?? null : null;
  }
}
