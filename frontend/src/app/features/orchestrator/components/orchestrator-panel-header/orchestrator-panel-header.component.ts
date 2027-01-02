import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, computed, input, output } from '@angular/core';
import {
  StudioIconComponent,
  type StudioIconName,
} from '@studio/ui/components/studio-icon/studio-icon.component';
import {
  pageTypeIcon,
  pageTypeLabel,
  type PageContext,
} from '../../../../models/page-context.model';
import type { ChatExecutionContext } from '../../models/orchestrator.model';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

export type PanelExecutionState = 'active' | 'ready' | 'resolving';

/** Chat execution context state to indicator tone and label. */
export const PANEL_EXECUTION_STATUS: Readonly<Record<PanelExecutionState, { tone: StatusTone; label: string }>> = {
  active: { tone: 'running', label: 'Active' },
  ready: { tone: 'success', label: 'Ready' },
  resolving: { tone: 'neutral', label: 'Resolving' },
};

interface PanelContextIdentity {
  icon: StudioIconName;
  type: string;
  name: string;
}

@Component({
  selector: 'app-orchestrator-panel-header',
  standalone: true,
  imports: [AppTooltipDirective, StudioIconComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-panel-header.component.html',
  styleUrl: './orchestrator-panel-header.component.scss',
  host: { '[class.is-embedded]': 'embedded()', '[class.is-card]': 'cardKey() !== null' },
})
export class OrchestratorPanelHeaderComponent {
  readonly embedded = input(false);
  /** Key of the card page beside the chat (AGT-5860): the head says "Chat" and the key, the rest shrinks to icons. */
  readonly cardKey = input<string | null>(null);
  readonly project = input<string | null>(null);
  readonly taskKey = input<string | null>(null);
  readonly taskTitle = input<string | null>(null);
  /** Dossier catalogue key (e.g. `AGT-W43`), set only for a workbench-scoped chat (AGT-2725). */
  readonly workbenchKey = input<string | null>(null);
  readonly workbenchTitle = input<string | null>(null);
  readonly pageContext = input<PageContext | null>(null);
  readonly contextKey = input<string | null>(null);
  readonly executionContext = input<ChatExecutionContext | null>(null);
  readonly actionsOpen = input(false);
  readonly active = input(false);
  /** Toggles the side sheet's context actions popover (pin, debug, settings, refresh). */
  readonly actionsToggle = output<void>();
  /** Opens or focuses the Chats panel in the left Studio sidebar. */
  readonly chatsPanelRequest = output<void>();

  readonly identity = computed<PanelContextIdentity>(() => {
    const page = this.pageContext();
    const project = this.project();
    if (page && page.projectName === project) {
      return {
        icon: pageTypeIcon(page.pageType),
        type: pageTypeLabel(page.pageType),
        name: page.title,
      };
    }
    if (this.taskKey()) {
      const taskName = [this.taskKey(), this.taskTitle()].filter(Boolean).join(' · ');
      return { icon: 'code', type: 'Task', name: taskName };
    }
    if (this.workbenchKey()) {
      const workbenchName = [this.workbenchKey(), this.workbenchTitle()].filter(Boolean).join(' · ');
      return { icon: 'eye', type: 'Dossier', name: workbenchName };
    }
    if (this.contextKey() === 'global')
      return { icon: 'bot', type: 'Global', name: 'All projects' };
    if (project) return { icon: 'folder', type: 'Project', name: project };
    return { icon: 'bot', type: 'Chat', name: 'No context selected' };
  });

  readonly identityTitle = computed(() => `${this.identity().type}: ${this.identity().name}`);
  readonly executionHostLabel = computed(() => {
    const context = this.executionContext();
    if (!context) return 'Runner unavailable';
    return context.executionKind === 'local' ? 'Local' : context.hostName;
  });
  readonly executionRepoLabel = computed(() => {
    const context = this.executionContext();
    if (!context) return '';
    return context.state === 'ready' && context.repoPath ? context.repoPath : 'Resolving checkout';
  });
  readonly executionRevisionLabel = computed(() => {
    const context = this.executionContext();
    if (!context) return '';
    if (context.state !== 'ready' || !context.repoPath) return context.branch ?? 'project';
    return `· ${context.branch ?? 'detached'}@${context.headSha?.slice(0, 8) ?? 'unknown'}`;
  });
  readonly executionRefLabel = computed(() => {
    const revision = this.executionRevisionLabel().replace(/^·\s*/, '');
    return [this.executionRepoLabel(), revision].filter(Boolean).join(' · ');
  });
  readonly executionTitle = computed(() => {
    const context = this.executionContext();
    if (!context) return 'Execution context unavailable';
    return [
      `Execution: ${this.executionHostLabel()}`,
      `Repository: ${context.repoPath ?? 'resolving'}`,
      `Branch: ${context.branch ?? 'unknown'}`,
      `HEAD: ${context.headSha ?? 'unknown'}`,
    ].join('\n');
  });
  readonly statusState = computed((): PanelExecutionState => {
    if (this.active()) return 'active';
    return this.executionContext()?.state === 'ready' ? 'ready' : 'resolving';
  });
  readonly status = computed(() => PANEL_EXECUTION_STATUS[this.statusState()]);
}
