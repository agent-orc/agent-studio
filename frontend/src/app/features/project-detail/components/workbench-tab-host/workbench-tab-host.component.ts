import { ChangeDetectionStrategy, Component, inject, input, output } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { WorkbenchDocument, WorkbenchOverviewItem } from '../../../../models/project-docs.model';
import { StudioTabStateService } from '../../../../core/navigation/studio-tab-state.service';
import { studioTabKey } from '../../../../core/navigation/studio-tab';
import { WorkbenchOverviewComponent } from '../workbench-overview/workbench-overview.component';
import { WorkbenchViewerComponent } from '../workbench-viewer/workbench-viewer.component';

/**
 * Lazy boundary for repository document tabs. These views are opened rarely
 * compared with the board, so their viewer and decision UI stay out of the
 * initial application bundle while preserving the existing tab contract.
 */
@Component({
  selector: 'app-workbench-tab-host',
  standalone: true,
  imports: [LoadingSurfaceComponent, WorkbenchOverviewComponent, WorkbenchViewerComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './workbench-tab-host.component.html',
  styleUrl: './workbench-tab-host.component.scss',
})
export class WorkbenchTabHostComponent {
  readonly mode = input.required<'overview' | 'viewer'>();
  readonly projectName = input<string | null>(null);
  readonly projectId = input<string | null>(null);
  readonly projectNames = input<readonly string[]>([]);
  readonly objectFocus = input<string>();
  readonly workbenchId = input<string | null>(null);
  readonly openWorkbench = output<WorkbenchOverviewItem>();
  readonly openWiki = output<{ relPath: string; reuse: 'replace-current' | 'new' }>();
  private readonly tabState = inject(StudioTabStateService);

  /**
   * A tab opened by route (deep link or reload) starts without the
   * catalogue key a click-opened tab already carries. Patch it in once the
   * viewer resolves the document, so the orchestrator side sheet's Dossier
   * scope (AGT-2725) is available regardless of how the tab was opened.
   */
  onDocumentResolved(document: WorkbenchDocument): void {
    const projectName = this.projectName();
    const workbenchId = this.workbenchId();
    if (!projectName || !workbenchId) return;
    const active = this.tabState.activeTab();
    if (active?.kind !== 'workbench' || active.projectName !== projectName
      || active.workbenchId !== workbenchId || active.objectFocus !== this.objectFocus()) return;
    this.tabState.retarget(studioTabKey(active), {
      ...active,
      title: document.workbench.title,
      key: document.workbench.key ?? undefined,
    });
  }
}
