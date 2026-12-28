import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked, viewChild, ElementRef } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { dossierRoute } from '../../../services/dossier-reference.util';
import { ProjectDocsService } from '../../../services/project-docs.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { DossierDeciderService, DossierDecisionRailComponent, DossierReportFrameComponent, dossierDecisionDesk } from '../../dossier-reader';
import { resolveProject } from '../goal-page.model';

/**
 * The page of a goal (AGT-5554): its document of the kind `goal`, read in the
 * sandboxed report frame, and above it the decisions of that document. Rail and
 * report share one decision state, as in the Dossier reader (AGT-5555).
 */
@Component({
  selector: 'app-goal-document',
  imports: [DossierDecisionRailComponent, DossierReportFrameComponent, LoadingSurfaceComponent],
  templateUrl: './goal-document.html',
  styleUrl: './goal-document.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class GoalDocumentComponent {
  /** The project as the address names it: registry id, display name or short code. */
  readonly projectId = input.required<string>();
  readonly documentId = input.required<string>();
  readonly documentTitle = input.required<string>();

  private readonly docs = inject(ProjectDocsService);
  private readonly lookup = inject(ProjectLookupService);

  readonly document = signal<WorkbenchDocument | null>(null);
  readonly failed = signal(false);
  private readonly project = computed(() => resolveProject(this.lookup.allProjects(), this.projectId()));
  /** Links and pictures of the document resolve against the project's display name. */
  readonly projectName = computed(() => this.project()?.displayName ?? this.projectId());
  readonly href = computed(() => dossierRoute(this.project()?.id ?? this.projectId(), this.documentId()));
  /** The document is read again after an answer; until then no other answer can start from the old text. */
  readonly refreshing = signal(false);
  private readonly mayDecide = inject(DossierDeciderService).mayDecide;
  /** The document takes no answers any more, or the person may not give them. */
  readonly readonly = computed(() => {
    const workbench = this.document()?.workbench;
    return !this.mayDecide() || workbench?.status === 'archived' || workbench?.decision?.state === 'succeeded';
  });
  readonly locked = computed(() => this.refreshing() || this.failed());
  readonly closed = computed(() => this.readonly() || this.locked());
  readonly desk = dossierDecisionDesk({
    projectName: this.projectName, document: this.document, locked: this.closed, saved: () => this.refresh(),
  });
  private readonly frame = viewChild(DossierReportFrameComponent);
  private readonly panel = viewChild<ElementRef<HTMLElement>>('panel');
  private request = 0;

  constructor() {
    effect(() => {
      this.projectId();
      this.documentId();
      untracked(() => this.load());
    });
  }

  load(): void {
    this.document.set(null);
    this.refresh();
  }

  /** Reads the document again and leaves the shown one in place until the answer is there. */
  refresh(): void {
    const request = ++this.request;
    this.refreshing.set(true);
    this.failed.set(false);
    const finish = (update: () => void) => {
      if (request !== this.request) return;
      this.refreshing.set(false);
      update();
    };
    this.docs.getWorkbench(this.projectId(), this.documentId()).subscribe({
      next: document => finish(() => this.document.set(document)),
      error: () => finish(() => this.failed.set(true)),
    });
  }

  reveal(questionId: string): void {
    this.desk.active.set(questionId);
    this.panel()?.nativeElement.scrollIntoView({ block: 'start' });
    this.frame()?.reveal(questionId);
  }
}
