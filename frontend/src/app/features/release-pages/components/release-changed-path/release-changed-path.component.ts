import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { changedPathHref } from '../../release-page-links';
import type { ReleaseChangedPath, ReleaseProductState } from '../../release-pages.model';

const KIND_LABELS: Record<string, string> = {
  'current-state': 'Current state', guide: 'Guide', reference: 'Reference', dossier: 'Dossier page',
  document: 'Document', prompt: 'Prompt', skill: 'Skill', 'agent-doc': 'Agent doc', rule: 'Rule', charter: 'Charter',
};

const STATUS_LABELS: Record<ReleaseChangedPath['status'], string> = {
  added: 'Added', changed: 'Changed', removed: 'Removed', renamed: 'Renamed',
};

export function releaseChangeKindLabel(kind: string): string {
  return KIND_LABELS[kind] ?? kind;
}

/**
 * One changed document, guide or instruction of a release: status, path
 * linked to its Studio page, and kind. `productState` is the AGT-4785 slot:
 * it renders nothing while null and the product state badge once the
 * product state service supplies it.
 */
@Component({
  selector: 'app-release-changed-path',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [StatusIndicatorComponent],
  templateUrl: './release-changed-path.component.html',
  styleUrl: './release-changed-path.component.scss',
  host: { 'data-testid': 'release-changed-path', '[attr.data-kind]': 'change().kind', '[class.no-kind]': '!showKind()' },
})
export class ReleaseChangedPathComponent {
  readonly change = input.required<ReleaseChangedPath>();
  readonly projectRef = input.required<string>();
  /** Lists grouped under a kind heading leave the kind out of the row. */
  readonly showKind = input(true);
  /** AGT-4785 slot: the product state badge of this document or instruction; nothing renders while null. */
  readonly productState = input<ReleaseProductState | null>(null);

  readonly href = computed(() => changedPathHref(this.projectRef(), this.change()));
  readonly statusLabel = computed(() => STATUS_LABELS[this.change().status] ?? this.change().status);
  readonly kindLabel = computed(() => releaseChangeKindLabel(this.change().kind));
}
