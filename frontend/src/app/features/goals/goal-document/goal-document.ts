import { ChangeDetectionStrategy, Component, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { WorkbenchDocument } from '../../../models/project-docs.model';
import { AuthService } from '../../../services/auth.service';
import { dossierRoute } from '../../../services/dossier-reference.util';
import { ProjectDocsService } from '../../../services/project-docs.service';
import { ProjectLookupService } from '../../../services/project-lookup.service';
import { PublicDemoModeService } from '../../../services/public-demo-mode.service';
import { ShellAccessService } from '../../../services/shell-access.service';
import {
  DECISION_OWNER, DossierDecisionRailComponent, DossierReportFrameComponent, documentSettled, dossierDecisionSession,
  progressSummary,
} from '../../dossier-reader';
import { resolveProject } from '../goal-page.model';

/**
 * The page of a goal (AGT-5554): the decisions of its document of the kind
 * `goal`, then the document in the sandboxed report frame. The Owner answers the
 * questions here (AGT-5555); rail and document share the decision state of the
 * Dossier reader. A person who may not decide reads questions and answers.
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
  /** The responsible member of the goal, who plans the cards of an answer without any. */
  readonly planner = input<string | null>(null);
  /** The document has a new answer or comment. */
  readonly answered = output<void>();

  private readonly docs = inject(ProjectDocsService);
  private readonly lookup = inject(ProjectLookupService);

  readonly document = signal<WorkbenchDocument | null>(null);
  readonly failed = signal(false);
  private readonly project = computed(() => resolveProject(this.lookup.allProjects(), this.projectId()));
  /** Links and pictures of the document resolve against the project's display name. */
  readonly projectName = computed(() => this.project()?.displayName ?? this.projectId());
  readonly href = computed(() => dossierRoute(this.project()?.id ?? this.projectId(), this.documentId()));
  private readonly access = inject(ShellAccessService);
  private readonly demo = inject(PublicDemoModeService);
  private readonly auth = inject(AuthService);
  /** The right the confirm route checks: writing documents of the project. */
  private readonly mayDecide = computed(() => !this.access.limited() && !this.demo.readOnly());
  private readonly settled = computed(() => { const document = this.document(); return !!document && documentSettled(document); });
  readonly canDecide = computed(() => this.mayDecide() && !this.settled());
  readonly notice = computed(() => !this.mayDecide() ? 'You can read the questions and answers. The Owner decides.'
    : this.settled() ? 'This document is closed. It takes no more answers.' : null);
  /** An answer is stored and the document is read again; what it shows stays until then. */
  private readonly refreshing = signal(false);
  readonly locked = computed(() => !this.canDecide() || this.refreshing());
  private readonly frame = viewChild(DossierReportFrameComponent);
  protected readonly session = dossierDecisionSession({
    projectName: this.projectName, document: this.document, locked: this.locked,
    actor: computed(() => this.auth.status()?.user?.displayName?.trim() || DECISION_OWNER),
    restore: () => this.frame()?.restore(),
    saved: () => this.refresh(),
  });
  /** What became of the answers, above the decisions (AGT-5557). */
  protected readonly counts = computed(() => progressSummary(this.session.states()));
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
    this.failed.set(false);
    this.read(() => this.failed.set(true));
  }

  protected reveal(questionId: string): void {
    this.session.active.set(questionId);
    this.frame()?.reveal(questionId);
  }

  private refresh(): void {
    this.refreshing.set(true);
    this.answered.emit();
    // An old document would refuse the next answer, so a failed read shows the reload notice.
    this.read(() => { this.document.set(null); this.failed.set(true); });
  }

  private read(failed: () => void): void {
    const request = ++this.request;
    this.docs.getWorkbench(this.projectId(), this.documentId()).subscribe({
      next: document => {
        if (request !== this.request) return;
        this.document.set(document);
        this.refreshing.set(false);
      },
      error: () => {
        if (request !== this.request) return;
        this.refreshing.set(false);
        failed();
      },
    });
  }
}
