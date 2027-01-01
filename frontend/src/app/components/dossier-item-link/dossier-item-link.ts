import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { GraphPreviewDirective } from '../../features/focus-graph/references/graph-preview/graph-preview';
import { laneName } from '../../models/lane-presentation';
import { DossierAnchorRequestService } from '../../services/dossier-anchor-request.service';
import { dossierItemAnchor, type DossierItemTarget } from '../../services/dossier-item-reference.util';
import { DossierReferenceNavigationService } from '../../services/dossier-reference-navigation.service';
import type { DossierReference } from '../../services/dossier-reference.util';
import { TaskReferenceNavigationService } from '../../services/task-reference-navigation.service';

const DECISION_STATUS: Record<string, string> = {
  decided: 'Decided',
  superseded: 'Superseded',
  open: 'Open',
  assumed: 'Assumed',
};
const CHOSEN_BY: Record<string, string> = {
  operator: 'chosen by the operator',
  document: 'recorded in the Dossier',
  recommendation: 'recommended',
  implementation: 'built by a linked card',
};

/**
 * One Dossier item named in card text, as a link (AGT-4756). A slice opens
 * the card created for it, or the Dossier's implementation section while no
 * card exists; a decision opens its anchor in the Dossier and names the chosen
 * option and status in the tooltip; a Dossier key opens the Dossier.
 */
@Component({
  selector: 'app-dossier-item-link',
  standalone: true,
  imports: [GraphPreviewDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './dossier-item-link.html',
  styleUrl: './dossier-item-link.scss',
})
export class DossierItemLinkComponent {
  readonly target = input.required<DossierItemTarget>();
  private readonly dossiers = inject(DossierReferenceNavigationService);
  private readonly tasks = inject(TaskReferenceNavigationService);
  private readonly anchors = inject(DossierAnchorRequestService);

  private readonly card = computed(() => {
    const target = this.target();
    return target.kind === 'slice' ? target.slice.card : null;
  });
  private readonly dossierName = computed(() => {
    const dossier = this.target().dossier;
    return dossier.key ?? dossier.title;
  });
  private readonly reference = computed<DossierReference>(() => {
    const target = this.target();
    return {
      id: target.dossier.id,
      key: target.dossier.key,
      title: target.dossier.title,
      status: target.dossier.status as DossierReference['status'],
      phase: null,
      pattern: null,
      valid: true,
      projectName: target.projectName,
      entryPath: target.dossier.entryPath,
    };
  });

  readonly route = computed(() => {
    const card = this.card();
    return card ? `#task:${card.key}` : this.dossiers.routeFor(this.reference());
  });
  /** What the link opens, for tests and assistive checks: a card key or a Dossier anchor. */
  readonly targetLabel = computed(() => {
    const card = this.card();
    if (card) return card.key;
    const anchor = dossierItemAnchor(this.target());
    return `${this.target().dossier.id}${anchor ? `#${anchor}` : ''}`;
  });
  readonly ariaLabel = computed(() => {
    const target = this.target();
    const card = this.card();
    if (target.kind === 'slice') {
      return card
        ? `Open card ${card.key} for planned card ${target.token}: ${target.slice.title}`
        : `Open planned card ${target.token} in Dossier ${this.dossierName()}`;
    }
    if (target.kind === 'decision') return `Open decision ${target.token} in Dossier ${this.dossierName()}`;
    return `Open Dossier ${this.dossierName()}: ${target.dossier.title}`;
  });
  readonly tooltip = computed(() => {
    const target = this.target();
    const dossier = `Dossier ${this.dossierName()}: ${target.dossier.title}`;
    if (target.kind === 'slice') {
      const card = this.card();
      return [
        `Planned card ${target.slice.id}: ${target.slice.title}`,
        card ? `Card ${card.key}: ${card.title}` : 'Opens the planned card in the Dossier.',
        card ? `Lane: ${laneName(card.state)}` : null,
        dossier,
      ].filter(Boolean).join('\n');
    }
    if (target.kind === 'decision') {
      const decision = target.decision;
      return [
        `Decision ${decision.label}`,
        decision.chosenOption
          ? `${decision.status === 'assumed' ? 'Built' : 'Chosen'}: ${decision.chosenOption}${decision.chosenBy ? ` (${CHOSEN_BY[decision.chosenBy] ?? decision.chosenBy})` : ''}`
          : 'No option chosen yet',
        `Status: ${DECISION_STATUS[decision.status] ?? decision.status}`,
        dossier,
      ].join('\n');
    }
    return dossier;
  });

  readonly preview = computed(() => {
    const item = this.target();
    const id = item.dossier.id;
    const focus = item.kind === 'slice' ? `planned:${id}:${item.slice.index}`
      : item.kind === 'decision' ? `decision:${id}:${item.decision.code}` : `document:${id}`;
    return { project: item.projectName, focus, title: item.token, detail: this.tooltip() };
  });

  open(event: MouseEvent): void {
    // Board cards and result bodies act on clicks; this link only navigates.
    event.stopPropagation();
    if (event.ctrlKey || event.metaKey || event.shiftKey || event.button !== 0) return;
    event.preventDefault();
    const card = this.card();
    if (card) {
      if (!this.tasks.openReference(card.key)) this.tasks.openCreatedTask(card.watchPath, card.id);
      return;
    }
    const anchor = dossierItemAnchor(this.target());
    if (anchor) this.anchors.ask(this.target().projectName, this.target().dossier.id, anchor);
    else this.anchors.clear();
    this.dossiers.openDossier(this.reference());
  }
}
