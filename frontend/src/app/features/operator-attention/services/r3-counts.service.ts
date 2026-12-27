import { Injectable, computed, inject } from '@angular/core';
import { ShellAccessService } from '../../../services/shell-access.service';
import { documentColumn } from '../../../models/dossier-presentation';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { settledBy } from '../../../utils/first-load';
import { decisionQueue } from '../decision-desk/decision-queue';
import { decisionWaitingGroups, type DecisionPanelKey } from '../decision-desk/decision-waiting';
import { OperatorAttentionService } from './operator-attention.service';

/** R3: the shell and page counters read the same unfiltered view inventories. */
@Injectable({ providedIn: 'root' })
export class R3CountsService {
  private readonly access = inject(ShellAccessService);
  private readonly scope = inject(WorkspaceScopeService);
  private readonly attention = inject(OperatorAttentionService);
  private readonly catalogue = inject(DossierCatalogueService);

  readonly queue = computed(() => this.access.operator()
    ? decisionQueue(this.attention.decisions().filter(item => this.scope.includes(item.project)))
    : []);

  readonly panels = computed(() => this.access.operator()
    ? decisionWaitingGroups(this.queue(), this.scope.grouped())
    : []);

  /**
   * Whether the decision counts come from an answer (AGT-5403). The board has
   * the cards; the attention facts can add rows, so the count waits for them.
   */
  readonly decisionsRead = settledBy(this.scope.boardRead, this.attention.factsRead);

  readonly counts = computed(() => {
    const count = (key: DecisionPanelKey) => this.panels().find(panel => panel.key === key)?.count ?? 0;
    const escalatedCount = count('escalated');
    const humanReviewCount = count('human-review');
    const pendingReleaseCount = count('release');
    const documents = this.documents();
    return {
      escalatedCount,
      humanReviewCount,
      decisionsTotal: escalatedCount + humanReviewCount + pendingReleaseCount,
      pendingReleaseCount,
      otherDecisionsCount: count('other'),
      activeDocsCount: documents?.activeDocsCount,
      archivedDocsCount: documents?.archivedDocsCount,
    };
  });

  private readonly documents = computed(() => {
    const overview = this.catalogue.overview();
    if (!Array.isArray(overview?.items)) return undefined;
    let activeDocsCount = 0;
    let archivedDocsCount = 0;
    for (const { workbench } of overview.items) {
      const column = documentColumn(workbench);
      if (column === 'archived') archivedDocsCount++;
      else if (column !== null) activeDocsCount++;
    }
    return { activeDocsCount, archivedDocsCount };
  });
}
