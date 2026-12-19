import { ChangeDetectionStrategy, Component, effect, inject, input, signal } from '@angular/core';
import { ProductStateBadgeComponent } from '@studio/ui';
import { catchError, of } from 'rxjs';
import type { ProductStateEntry } from '../../../../models/product-state.model';
import { ProductStateService } from '../../../../services/product-state.service';

/**
 * The product state of one document in its page header (AGT-4785): one
 * `GET /api/product-state` read and the shared badge. Nothing renders while
 * it loads or when the state is unknown, so the header never shows a
 * speculative block.
 */
@Component({
  selector: 'app-document-product-state',
  standalone: true,
  imports: [ProductStateBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './document-product-state.component.html',
  styleUrl: './document-product-state.component.scss',
})
export class DocumentProductStateComponent {
  readonly projectName = input.required<string>();
  readonly documentId = input.required<string>();
  readonly compact = input(true);
  readonly testId = input('document-product-state');

  private readonly states = inject(ProductStateService);
  readonly entry = signal<ProductStateEntry | null>(null);

  constructor() {
    effect((onCleanup) => {
      const project = this.projectName();
      const id = this.documentId();
      this.entry.set(null);
      const subscription = this.states.read(project, { documents: [id] })
        .pipe(catchError(() => of(null)))
        .subscribe(response => {
          const entry = response?.documents.find(item => item.subject === id) ?? null;
          this.entry.set(entry && entry.state !== 'unknown' ? entry : null);
        });
      onCleanup(() => subscription.unsubscribe());
    });
  }
}
