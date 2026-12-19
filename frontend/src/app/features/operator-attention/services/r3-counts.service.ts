import { Injectable, computed, inject } from '@angular/core';
import { ShellAccessService } from '../../../services/shell-access.service';
import { documentColumn } from '../../../models/dossier-presentation';
import { DossierCatalogueService } from '../../../services/dossier-catalogue.service';
import { WorkspaceScopeService } from '../../../services/workspace-scope.service';
import { decisionQueue } from '../decision-desk/decision-queue';
import { decisionWaitingGroups } from '../decision-desk/decision-waiting';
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

  readonly counts = computed(() => {
    const [escalated, review, other] = this.panels();
    const escalatedCount = escalated?.count ?? 0;
    const humanReviewCount = review?.count ?? 0;
    const documents = this.documents();
    return {
      escalatedCount,
      humanReviewCount,
      decisionsTotal: escalatedCount + humanReviewCount,
      otherDecisionsCount: other?.count ?? 0,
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
