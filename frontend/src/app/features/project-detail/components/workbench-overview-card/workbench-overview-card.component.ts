import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, inject, input, output } from '@angular/core';
import { CopyableTaskKeyComponent } from '../../../../components/copyable-task-key/copyable-task-key.component';
import { TagChipsComponent } from '../../../../components/tag-chips/tag-chips.component';
import { TagProposalsComponent } from '../../../../components/tag-proposals/tag-proposals.component';
import {
  TaskReferenceMicrocardComponent,
  type TaskReferenceStatus,
} from '../../../../components/task-reference-microcard/task-reference-microcard';
import { StudioIconComponent, type StudioIconName } from '@studio/ui/components/studio-icon/studio-icon.component';
import type { ArticlePattern, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { WorkbenchReviewTagComponent } from '../workbench-review-tag/workbench-review-tag.component';
import { documentStateCheckDetail, dossierKindLabel, dossierStatusLabel, dossierStatusTone } from '../../../../models/dossier-presentation';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ProductStateBadgeComponent, type ProductStateValue } from '@studio/ui';

type OverviewCardMode = 'decision' | 'current' | 'invalid' | 'history';

@Component({
  selector: 'app-workbench-overview-card',
  standalone: true,
  imports: [
    AppTooltipDirective,
    CopyableTaskKeyComponent,
    TagChipsComponent,
    TagProposalsComponent,
    StudioIconComponent,
    TaskReferenceMicrocardComponent,
    WorkbenchReviewTagComponent,
    StatusIndicatorComponent,
    ProductStateBadgeComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workbench-overview-card.component.html',
  styleUrl: './workbench-overview-card.component.scss',
  host: {
    'class': 'workbench-overview__row',
    'role': 'article',
    '[class.workbench-overview__row--invalid]': "mode() === 'invalid'",
    '[class.workbench-overview__row--history]': "mode() === 'history'",
    '[attr.data-testid]': 'itemTestId()',
  },
})
export class WorkbenchOverviewCardComponent {
  readonly item = input.required<WorkbenchOverviewItem>();
  readonly mode = input.required<OverviewCardMode>();
  readonly references = input<readonly TaskReferenceStatus[]>([]);
  readonly referencesLoading = input(false);
  /** Product state of the document (AGT-4785); null until the board's batch read answers. */
  readonly productState = input<ProductStateValue | null>(null);
  readonly excerptExpanded = input(false);
  readonly excerptCanExpand = input(false);
  readonly openRequested = output<void>();
  readonly excerptToggleRequested = output<void>();

  private readonly projects = inject(ProjectLookupService);
  readonly project = computed(() => this.projects.getProjectDisplay(this.item().projectName));
  readonly itemTestId = computed(() => `workbench-overview-item-${this.item().projectName}-${this.item().workbench.id}`);
  readonly keyTestId = computed(() => `workbench-overview-key-${this.item().projectName}-${this.item().workbench.id}`);
  readonly excerptId = computed(() => `workbench-overview-excerpt-${this.itemKey().replace(/[^a-zA-Z0-9_-]+/g, '-')}`);
  readonly excerptToggleTestId = computed(() => `workbench-overview-excerpt-toggle-${this.item().projectName}-${this.item().workbench.id}`);
  /** The server's kind label; a payload without it (an older server) labels the kind id. */
  readonly kindLabel = computed(() => this.item().workbench.kindLabel || dossierKindLabel(this.item().workbench.kind));
  readonly actionsTestId = computed(() => `workbench-overview-actions-${this.item().projectName}-${this.item().workbench.id}`);

  statusLabel(): string {
    return dossierStatusLabel(this.item().workbench);
  }

  statusTone(): StatusTone {
    return dossierStatusTone(this.item().workbench);
  }

  checkDetail(): string | null {
    return documentStateCheckDetail(this.item().workbench);
  }

  updatedLabel(): string {
    return new Intl.DateTimeFormat('en-US', {
      dateStyle: 'medium',
      timeStyle: 'short',
    }).format(new Date(this.item().workbench.updatedAtUtc));
  }

  keyLabel(): string {
    return this.item().workbench.key ?? this.item().workbench.id;
  }

  openDecisionCount(): number {
    const workbench = this.item().workbench;
    return workbench.openDecisionCount ?? (workbench.status === 'decision-pending' ? 1 : 0);
  }

  documentPattern(): ArticlePattern {
    return this.item().workbench.pattern === 'ui' ? 'ui' : 'concept';
  }

  patternIcon(): StudioIconName {
    return this.documentPattern() === 'ui' ? 'grid' : 'book';
  }

  private itemKey(): string {
    return `${this.item().projectName}:${this.item().workbench.id}`;
  }
}
