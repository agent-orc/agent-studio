import { ChangeDetectionStrategy, Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { dossierRoute } from '../../../services/dossier-reference.util';
import { ProjectDocsService } from '../../../services/project-docs.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { DossierReportFrameComponent, decisionStates, reportResponses } from '../../dossier-reader';
import { resolveProject } from '../goal-page.model';

/**
 * The page of a goal (AGT-5554): its document of the kind `goal`, read in the
 * sandboxed report frame. The answers recorded so far are shown, not changed;
 * answering here follows in AGT-5555.
 */
@Component({
  selector: 'app-goal-document',
  imports: [DossierReportFrameComponent, LoadingSurfaceComponent],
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
  readonly responses = computed(() => {
    const document = this.document();
    return document ? reportResponses(decisionStates(document)) : [];
  });
  private request = 0;

  constructor() {
    effect(() => {
      this.projectId();
      this.documentId();
      untracked(() => this.load());
    });
  }

  load(): void {
    const request = ++this.request;
    this.document.set(null);
    this.failed.set(false);
    this.docs.getWorkbench(this.projectId(), this.documentId()).subscribe({
      next: document => { if (request === this.request) this.document.set(document); },
      error: () => { if (request === this.request) this.failed.set(true); },
    });
  }
}
