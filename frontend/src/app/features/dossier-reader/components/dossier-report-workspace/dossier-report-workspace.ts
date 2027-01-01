import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, input, output, signal, viewChild } from '@angular/core';
import { PaneTabsComponent, type PaneTabDef } from '@studio/ui/components/pane-tabs/pane-tabs.component';
import type { WorkbenchDocument } from '../../../../models/project-docs.model';
import { DECISION_OWNER } from '../../models/decision-state.model';
import { dossierDecisionSession } from '../../state/dossier-decision-session';
import { DossierDecisionRailComponent } from '../dossier-decision-rail/dossier-decision-rail';
import { DossierReportFrameComponent } from '../dossier-report-frame/dossier-report-frame';

type RailTab = 'decisions' | 'comments';

/**
 * UI-1 (UI-D1 to UI-D3): the Report and Decisions workspace of a Dossier. The
 * delivered report fills about two thirds of the width; the decision rail sits
 * beside it and can be hidden for a full-width reading mode. Report and rail
 * share one decision state (`dossierDecisionSession`); Confirm records the
 * shown choices in the Dossier. Hosts add their own actions to the rail foot
 * (`[railFoot]`) and may add a comments panel (`[railComments]`).
 */
@Component({
  selector: 'app-dossier-report-workspace',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, DossierReportFrameComponent, DossierDecisionRailComponent, PaneTabsComponent],
  templateUrl: './dossier-report-workspace.html',
  styleUrl: './dossier-report-workspace.scss',
})
export class DossierReportWorkspaceComponent {
  readonly projectName = input.required<string>();
  readonly document = input.required<WorkbenchDocument>();
  /** True when no choice can change, for example outside Human review or while the host reloads the Dossier. */
  readonly locked = input(false);
  /** Who confirms. */
  readonly actor = input(DECISION_OWNER);
  /** The number of host comments for the Comments tab; null shows no Comments tab. */
  readonly comments = input<number | null>(null);
  /** After a confirmation, successful or not: the host reloads the Dossier. */
  readonly saved = output<void>();

  private readonly frame = viewChild(DossierReportFrameComponent);

  protected readonly session = dossierDecisionSession({
    projectName: this.projectName, document: this.document, locked: this.locked, actor: this.actor,
    restore: () => this.frame()?.restore(), saved: () => this.saved.emit(),
  });
  readonly states = this.session.states;
  readonly reportAnswers = this.session.reportAnswers;
  readonly active = this.session.active;
  readonly busy = this.session.busy;
  readonly error = this.session.error;
  readonly reading = signal(false);
  readonly tab = signal<RailTab>('decisions');
  /** The one shared tab pattern (DR-27); the counts live in the rail itself, not in the tab label. */
  readonly tabs = computed<readonly PaneTabDef[]>(() => [
    { id: 'decisions', label: 'Decisions', testid: 'dossier-rail-tab-decisions' },
    { id: 'comments', label: 'Comments', badge: this.comments() ?? 0, testid: 'dossier-rail-tab-comments' },
  ]);

  selectTab(id: string): void {
    if (id === 'decisions' || id === 'comments') this.tab.set(id);
  }

  toggleReading(): void {
    this.reading.update(value => !value);
  }

  reveal(questionId: string): void {
    this.active.set(questionId);
    this.frame()?.reveal(questionId);
  }
}
