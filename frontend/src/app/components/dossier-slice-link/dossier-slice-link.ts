import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { GraphPreviewDirective } from '../../features/focus-graph/references/graph-preview/graph-preview';
import { BoardDocumentFocusDirective } from '../../features/board/document-focus/board-document-focus';
import { projectIdentity } from '../../services/project-identity.util';
import { dossierSlicePosition } from '../../models/dossier-presentation';
import type { TaskDossier } from '../../models/task.model';
import { DossierCatalogueService } from '../../services/dossier-catalogue.service';
import { DossierReferenceNavigationService } from '../../services/dossier-reference-navigation.service';
import { resolveDossierReference } from '../../services/dossier-reference.util';

/**
 * A card's primary Dossier and its slice position, as one link:
 * `Planned card 2 of 3 · Dossier AGT-W54` (AGT-3702). The link opens the Dossier view.
 * Until the catalogue resolves the path, the line names the Dossier folder as
 * plain text, because a link to an unresolved Dossier would lead nowhere.
 */
@Component({
  selector: 'app-dossier-slice-link',
  standalone: true,
  imports: [AppTooltipDirective, GraphPreviewDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './dossier-slice-link.html',
  styleUrl: './dossier-slice-link.scss',
})
export class DossierSliceLinkComponent {
  readonly dossier = input.required<TaskDossier>();
  readonly projectName = input.required<string>();
  readonly testId = input('dossier-slice-link');
  private readonly catalogue = inject(DossierCatalogueService);
  private readonly navigation = inject(DossierReferenceNavigationService);

  private readonly boardFocus = inject(BoardDocumentFocusDirective, { optional: true });
  readonly canHighlight = computed(() => !!this.boardFocus && !!this.dossier().path);
  readonly documentKey = computed(() => this.boardFocus?.documentKey(this.projectName(), this.dossier().path));
  readonly selected = computed(() => this.boardFocus?.active()?.key === this.documentKey());
  readonly color = computed(() => projectIdentity(this.documentKey() ?? this.dossier().path).border);
  readonly preview = computed(() => {
    const reference = this.reference();
    return reference ? { project: this.projectName(), focus: `document:${reference.id}`, title: reference.title }
      : null;
  });

  readonly reference = computed(() =>
    resolveDossierReference(this.dossier().path, this.catalogue.index(), this.projectName()));
  readonly position = computed(() => dossierSlicePosition(this.dossier()));
  readonly label = computed(() => {
    const name = this.reference()?.key ?? folderName(this.dossier().path);
    return [this.position(), `Dossier ${name}`].filter(Boolean).join(' · ');
  });
  readonly route = computed(() => {
    const reference = this.reference();
    return reference ? this.navigation.routeFor(reference) : null;
  });
  constructor() {
    this.catalogue.ensureLoaded().subscribe();
  }

  open(event: MouseEvent): void {
    event.stopPropagation();
    if (this.canHighlight()) {
      this.boardFocus?.toggle(this.projectName(), this.dossier());
      return;
    }
    const reference = this.reference();
    if (!reference || event.ctrlKey || event.metaKey || event.shiftKey || event.button !== 0) return;
    event.preventDefault();
    this.navigation.openDossier(reference);
  }
}

function folderName(path: string): string {
  const segments = path.replaceAll('\\', '/').split('/').filter(Boolean);
  return segments.length > 1 ? segments[segments.length - 2] : (segments[0] ?? path);
}
