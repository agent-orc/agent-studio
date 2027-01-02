import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { PaneTabsComponent, StatusIndicatorComponent, type PaneTabDef } from '@studio/ui';
import { TaskService } from '../../../../services/task.service';
import { OrchestratorChatActivityService } from '../../state/orchestrator-chat-activity.service';
import { buildChatSessionGroups } from '../../state/chat-session-list';
import { OrchestratorChatSessionsStore } from '../../state/orchestrator-chat-sessions.store';

const TAB_LABELS = {
  active: 'Active threads',
  drafts: 'Drafts',
  archived: 'Archived rooms',
} as const;
type ChatTab = keyof typeof TAB_LABELS;
const TAB_IDS = ['active', 'drafts', 'archived'] as const;

@Component({
  selector: 'app-chat-view',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, PaneTabsComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './chat-view.component.html',
  styleUrl: './chat-view.component.scss',
  host: { 'data-testid': 'chat-view' },
})
export class ChatViewComponent {
  private readonly store = inject(OrchestratorChatSessionsStore);
  private readonly activity = inject(OrchestratorChatActivityService);
  private readonly tasks = inject(TaskService);
  readonly loaded = this.store.loaded;
  readonly error = this.store.error;

  readonly activeTab = signal<ChatTab>('active');
  private readonly selectedKeys = signal<Partial<Record<ChatTab, string>>>({});
  private readonly groups = computed(() => {
    const sessions = this.store.sessions();
    const groups = buildChatSessionGroups({
      sessions,
      pendingContextKeys: this.activity.pendingContextKeys(),
      unreadContextKeys: this.store.unreadContextKeys(),
      now: Date.now(),
    });
    const details = new Map(sessions.map(session => [session.contextKey, session]));
    const titles = new Map(this.tasks.jobs().map(job => [`task:${job.projectName}/${job.taskKey}`, job.title]));
    const toThread = (row: typeof groups.active[number]) => {
      const session = details.get(row.contextKey);
      const title = titles.get(row.contextKey) || row.title;
      const summary = session?.summary?.trim();
      return { ...row, title, excerpt: summary && summary !== title ? summary : null };
    };
    return {
      active: [...groups.active, ...groups.recent].map(toThread),
      drafts: [],
      archived: groups.archived.map(toThread),
    };
  });

  readonly tabs = computed<readonly PaneTabDef[]>(() => TAB_IDS.map(id => ({
    id,
    label: TAB_LABELS[id],
    badge: id === 'drafts' || !this.loaded() || this.error() ? undefined : this.groups()[id].length,
    testid: `chat-tab-${id}`,
  })));
  readonly rows = computed(() => this.groups()[this.activeTab()]);
  readonly selectedThread = computed(() => {
    const rows = this.rows();
    const key = this.selectedKeys()[this.activeTab()];
    return rows.find(row => row.contextKey === key) ?? rows.at(0) ?? null;
  });

  readonly selectedContextKey = computed(() => this.selectedThread()?.contextKey ?? null);

  constructor() {
    inject(DestroyRef).onDestroy(this.store.attach());
    effect(() => {
      const key = this.selectedContextKey();
      if (key) untracked(() => this.store.markSeen(key));
    });
  }

  selectTab(id: string): void {
    const tab = TAB_IDS.find(candidate => candidate === id);
    if (tab) this.activeTab.set(tab);
  }

  selectThread(contextKey: string): void {
    this.selectedKeys.update(keys => ({ ...keys, [this.activeTab()]: contextKey }));
  }

  retry(): void {
    this.store.refresh();
  }
}
