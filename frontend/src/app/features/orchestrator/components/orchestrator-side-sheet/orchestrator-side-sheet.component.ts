import { GraphMentionsDirective } from '../../../focus-graph/references/graph-mention-picker/graph-mention-picker';
import { OrchestratorChatAttachmentsDirective } from './orchestrator-side-sheet.attachments';
import { OrchestratorChatRecipientDirective } from './orchestrator-side-sheet.recipient';
import { CardChat } from './orchestrator-side-sheet.card';
import { CardChatAskComponent } from '../card-chat-ask/card-chat-ask';
import { OrchestratorContextNoteComponent } from '../orchestrator-context-note/orchestrator-context-note.component';
import { chatMessageText } from '../../chat-attachment-policy';
import {
  ChangeDetectionStrategy,
  Component,
  OnDestroy,
  OnInit,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import type { Observable } from 'rxjs';
import { TaskService } from '../../../../services/task.service';
import { TASK_REFERENCE_CHAT_PROVIDER } from '../../../../services/task-reference-chat.provider';
import { setVisibleInterval, clearVisibleInterval, VisibleIntervalHandle } from '../../../../utils/visible-interval';
import type { WatchPathEntry } from '../../../../models/task.model';
import type {
  ChatExecutionContext, ChatExecutionReadiness, ComposerLocationContext, OrchestratorChatResponse, OrchestratorChatTurn,
  OrchestratorContextSourceOption,
} from '../../../../features/orchestrator';
import { AssignmentPanelComponent } from '../../../team-member-team';
import { OrchestratorThreadTimeline } from './orchestrator-thread-timeline';
import { dragPanelWidth } from './orchestrator-side-sheet.resize';
import type { QuestionChoice } from '../../chat-question';
import { chosenReply, type ChoiceBody } from '../../chat-handover';
import type { ChatSessionRow } from '../../state/chat-session-list';
import { ChatComponent } from 'coding-agent-chat/composer';
import { ArtifactSwitch, composerPlaceholder } from './orchestrator-side-sheet.artifact-switch';
import { receiveComposerHandoff } from './orchestrator-side-sheet.composer-handoff';
import { ConversationViewComponent } from 'coding-agent-chat/conversation';
import {
  ChatContextAttachment, ChatDraftAttachment, ChatEvent, ChatModelSelection, ChatQueuedFollowUp, ChatSubmitEvent,
} from 'coding-agent-chat/core';
import { SidesheetComponent } from '@studio/ui/components/sidesheet/sidesheet.component';
import { OrchestratorContextHeaderComponent } from '../orchestrator-context-header/orchestrator-context-header.component';
import { OrchestratorPanelHeaderComponent } from '../orchestrator-panel-header/orchestrator-panel-header.component';
import { ChatMemberMenuComponent } from '../chat-member-menu/chat-member-menu';
import { OrchestratorJumpLatestComponent } from '../orchestrator-jump-latest/orchestrator-jump-latest.component';
import { OrchestratorChatModelSourceComponent } from '../orchestrator-chat-model-source/orchestrator-chat-model-source.component';
import { OrchestratorArtifactWorkspaceComponent } from '../orchestrator-artifact-workspace/orchestrator-artifact-workspace.component';
import { OrchestratorContextReceiptComponent } from '../orchestrator-context-receipt/orchestrator-context-receipt.component';
import { OrchestratorContextPickerComponent } from '../orchestrator-context-picker/orchestrator-context-picker.component';
import { OrchestratorChatWaitingComponent } from '../orchestrator-chat-waiting/orchestrator-chat-waiting.component';
import { OrchestratorChatUsageHeaderComponent } from '../orchestrator-chat-usage-header/orchestrator-chat-usage-header.component';
import { OrchestratorChatOpinionsComponent } from '../orchestrator-chat-opinions/orchestrator-chat-opinions.component';
import { OrchestratorChatOpinionAskComponent } from '../orchestrator-chat-opinion-ask/orchestrator-chat-opinion-ask.component';
import { teamEditorHref } from '../../chat-opinion';
import { ProjectLookupService } from '../../../../services/project-lookup.service';
import { OrchestratorChatProposalsComponent } from '../orchestrator-chat-proposals/orchestrator-chat-proposals.component';
import { CardChatOpeningComponent } from '../card-chat-opening/card-chat-opening';
import { OrchestratorPanelStateService } from '../../state/orchestrator-panel-state.service';
import { OrchestratorChatActivityService } from '../../state/orchestrator-chat-activity.service';
import { OrchestratorChatSessionsStore } from '../../state/orchestrator-chat-sessions.store';
import { OrchestratorContextDigestService } from '../../state/orchestrator-context-digest.service';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { OrchestratorChatTurnStreamStore, type LiveChatTurn } from '../../state/orchestrator-chat-turn-stream.store';
import { OrchestratorChatFollowUpStore } from '../../state/orchestrator-chat-follow-ups.store';
import {
  buildOrchestratorConversationEvents, contextFreshnessTone, sameOrchestratorChatTurns, settleLocalTurns,
  type OptimisticOrchestratorChatTurn,
} from './orchestrator-side-sheet.util';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import {
  buildNavigationContextKey,
  buildWorkbenchContextKey,
  orchestratorContextErrorMessage,
  parseOrchestratorContextKey,
  resolveEffectiveContextKey,
} from './orchestrator-context-key.util';
import type { PageContext } from '../../../../models/page-context.model';
import {
  AUTOMATIC_CONTEXT_ATTACHMENT_ID,
  buildComposerContextAttachments,
  buildContextChipPresentation,
  buildCurrentTabSource,
} from '../../composer-location-context';
import { UiPreferencesService } from '../../../../core/workspace/ui-preferences.service';
import { PlanStripComponent } from '../../../plan-strip';
import { OrchestratorTaskPlanStore } from '../../state/orchestrator-task-plan.store';
import { StudioPanelStateService } from '../../../../core/navigation/studio-panel-state.service';
import { CardFocusService } from '../../../../services/card-focus.service';
import { ConversationScrollFocusDirective } from '../../../../directives/conversation-scroll-focus.directive';

/**
 * Push-layout side sheet hosting automatic context-keyed orchestrator chats.
 * The reusable composer owns chat interaction; this host owns app context,
 * transcript endpoints, and the ORCH-1 read digest.
 */
@Component({
  selector: 'app-orchestrator-side-sheet',
  standalone: true,
  imports: [CardChatOpeningComponent, GraphMentionsDirective, OrchestratorChatAttachmentsDirective, OrchestratorChatRecipientDirective,
    ChatComponent, AssignmentPanelComponent, ConversationViewComponent,
    ConversationScrollFocusDirective,
    SidesheetComponent,
    OrchestratorContextHeaderComponent,
    OrchestratorContextReceiptComponent,
    OrchestratorContextPickerComponent,
    OrchestratorChatWaitingComponent,
    OrchestratorChatUsageHeaderComponent, OrchestratorChatProposalsComponent, OrchestratorChatOpinionsComponent, OrchestratorChatOpinionAskComponent,
    OrchestratorPanelHeaderComponent, ChatMemberMenuComponent, OrchestratorJumpLatestComponent,
    OrchestratorChatModelSourceComponent, OrchestratorArtifactWorkspaceComponent,
    PlanStripComponent, StatusIndicatorComponent, CardChatAskComponent, OrchestratorContextNoteComponent,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-side-sheet.component.html',
  styleUrl: './orchestrator-side-sheet.component.scss',
  providers: [TASK_REFERENCE_CHAT_PROVIDER, OrchestratorContextDigestService, OrchestratorTaskPlanStore],
  host: {
    '[class.is-open]': 'open()',
    '[class.is-embedded]': 'embedded()',
    '[attr.inert]': 'open() ? null : ""',
    // Use the saved width while open; the host style sets the closed width.
    '[style.width.px]': 'open() && !embedded() ? panelWidth() : null'
  }
})
export class OrchestratorSideSheetComponent implements OnInit, OnDestroy {
  readonly jobService = inject(TaskService);
  readonly composerModel = inject(OrchestratorComposerModelService);
  readonly projects = input<string[]>([]);
  /** Undefined uses dock navigation. Null is the Chat view with no selected thread. */
  readonly thread = input<ChatSessionRow | null>();
  readonly embedded = computed(() => this.thread() !== undefined);
  readonly threadTitle = computed(() => {
    const thread = this.thread();
    if (!thread) return 'Conversation';
    return thread.scopeLabel === thread.title ? thread.title : `${thread.scopeLabel} · ${thread.title}`;
  });
  readonly preferredProject = input<string | null>(null);
  readonly requestedProject = input<{ projectName: string } | null>(null);
  readonly projectRequestHandled = output<{ projectName: string }>();
  /** One-shot shell event for an explicit project entry from an empty editor. */
  readonly projectEntryRevision = input(0);
  readonly watchPaths = input<WatchPathEntry[]>([]);
  /**
   * Canonical active-tab context, derived by Studio and rendered through
   * CAC's `composerContext` input.
   */
  readonly composerContext = input<ComposerLocationContext | null>(null);
  /** Active repository page carried inside the existing project chat. */
  readonly pageContext = input<PageContext | null>(null);

  /**
   * Phase 6 inputs: when a task detail is open, the host passes the
   * job id, title, and watch path so the side sheet can offer an
   * "Active task" tab whose chat sends Continue (mode: Steer)
   * follow-ups to that specific task. All three are required together;
   * the tab only shows when both id and title are non-empty.
   */
  readonly activeJobId = input<string | null>(null);
  readonly activeJobTitle = input<string | null>(null);
  readonly activeWatchPath = input<string | null>(null);

  /**
   * "Where am I" context-header inputs. The host resolves the lane/state
   * and the live run for the scope in view (the open task, or — on the
   * board — the running task in the active project) and hands them here so
   * the context header can render the operator's current location without
   * re-fetching. `activeJobKey` is the short display key (e.g. `AGT-1916`);
   * `activeJobState` is the canonical lane key; `activeRun` is non-null only
   * while a CLI run is executing in scope.
   */
  readonly activeJobKey = input<string | null>(null);
  readonly activeJobState = input<string | null>(null);
  readonly activeRun = input<{ model: string | null; startedAt: string | null } | null>(null);

  /**
   * Phase: Verbose Debug. Emitted when the user clicks the bug icon in the
   * sheet header while a task tab is in scope. The host (app shell) opens
   * the read-only Verbose Debug overlay against the active task by fetching
   * its evidence (cli output, run timeline, screenshots) and feeding the
   * shared `<app-verbose-debug-overlay>` component.
   */
  readonly openVerboseDebug = output<{ jobId: string; watchPath: string; jobTitle: string | null }>();

  readonly openJobDetail = output<{ jobId: string; watchPath: string }>();

  /**
   * Emitted when the user clicks the settings (⚙) button in the sidesheet
   * header. The host opens the Orchestrator Settings modal (which uses the
   * project-shell rail + panel layout). The modal replaces the former
   * inline "Logic" tab so the sidesheet stays Chat-centric.
   */
  readonly openSettings = output<void>();
  readonly navigateToContext = output<string>();

  /** Persisted open/closed and resize state for the panel. */
  private readonly panelState = inject(OrchestratorPanelStateService);
  readonly chatActivity = inject(OrchestratorChatActivityService);
  private readonly uiPreferences = inject(UiPreferencesService);
  private readonly studioPanels = inject(StudioPanelStateService);
  private readonly cardFocus = inject(CardFocusService);
  /** Shared with the left sidebar Chats panel: sessions, unread state, open key. */
  readonly sessionsStore = inject(OrchestratorChatSessionsStore);
  readonly open = computed(() => this.embedded() ? !!this.thread() : this.panelState.open());
  readonly panelWidth = this.panelState.width;
  readonly activeProject = signal<string | null>(null);
  readonly selectedContextKey = signal<string | null>(null);
  private readonly selectedContextNavigationKey = signal<string | null>(null);
  readonly contextSessions = this.sessionsStore.sessions;
  readonly activeChatCount = computed(() =>
    this.chatActivity.workingContextKeys(this.contextSessions()).size);
  /** Overlay with pin, debug, settings, refresh, and the context include toggle. */
  readonly contextActionsOpen = signal(false);
  readonly contextDigestState = inject(OrchestratorContextDigestService);
  readonly contextFreshnessTone = computed(() => { const d = this.contextDigestState; return contextFreshnessTone(
    { refreshing: d.refreshing(), error: d.error() !== null, loading: d.loading(), hasDigest: d.activeDigest() !== null }); });
  readonly taskPlanState = inject(OrchestratorTaskPlanStore);

  private readonly selectedSession = computed(() => {
    const key = this.effectiveSelectionKey();
    return key ? this.contextSessions().find(session => session.contextKey === key) ?? null : null;
  });

  private readonly selectedTask = computed(() => {
    const session = this.selectedSession();
    if (!session || session.kind !== 'task') return null;
    return this.jobService.jobs().find(job => job.projectName === session.projectId
      && (job.taskKey === session.taskKey || job.displayKey === session.taskKey || job.key === session.taskKey)) ?? null;
  });

  /**
   * MC-2 (Concept §4): the side sheet's context follows the operator's
   * navigation — a task page yields a `task` context, the board yields a
   * `project` context. `pinned` freezes that so navigating away no longer
   * auto-switches the sheet; the frozen scope is captured in
   * {@link pinnedSnapshot} at pin time. There is deliberately no "create
   * context" UI: the context is derived from navigation, never authored.
   */
  readonly pinned = signal(false);
  private readonly pinnedSnapshot = signal<{
    project: string | null;
    jobId: string | null;
    jobTitle: string | null;
    jobKey: string | null;
    jobState: string | null;
    watchPath: string | null;
    workbenchProject: string | null;
    workbenchKey: string | null;
  } | null>(null);

  /**
   * Synchronous active-tab task projection shared with the visible composer
   * footer. It wins over the asynchronously hydrated detail inputs so the
   * request cannot briefly fall back to board scope during a tab switch.
   */
  private readonly composerTaskContext = computed(() => {
    if (this.pageContext()) return null;
    const context = this.composerContext();
    return context?.taskKey ? context : null;
  });

  /**
   * True while the active Studio tab is a dedicated Dossier tab (the
   * `#/projects/<slug>/workbenches/<id>` route), as opposed to a Wiki-style
   * page viewer that merely happens to render a Dossier's `index.html`
   * (`pageContext()?.pageType === 'workbench'`). Those are two different
   * navigation surfaces (AGT-2725): only the dedicated tab owns its own
   * chat session and mandatory context, matching `WorkbenchTab.key`.
   */
  private readonly isWorkbenchTab = computed(() =>
    !this.pageContext()
    && this.composerContext()?.surface === 'Dossier'
    && !!this.composerContext()?.referenceKey);
  private readonly liveWorkbenchProject = computed(() =>
    this.isWorkbenchTab() ? (this.composerContext()?.project ?? null) : null);
  private readonly liveWorkbenchKey = computed(() =>
    this.isWorkbenchTab() ? (this.composerContext()?.referenceKey ?? null) : null);

  private readonly navigationProject = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.project ?? null)
      : (this.pageContext()?.projectName ?? this.composerTaskContext()?.project ?? this.activeProject()));
  private readonly navigationJobId = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.jobId ?? null)
      : (this.composerTaskContext()?.taskId ?? this.activeJobId()));
  private readonly navigationJobTitle = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.jobTitle ?? null)
      : (this.composerTaskContext()?.taskTitle ?? this.activeJobTitle()));
  private readonly navigationJobKey = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.jobKey ?? null)
      : (this.composerTaskContext()?.taskKey ?? this.activeJobKey()));
  private readonly navigationJobState = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.jobState ?? null)
      : (this.composerTaskContext()?.taskState ?? this.activeJobState()));
  private readonly navigationWatchPath = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.watchPath ?? null)
      : (this.composerTaskContext()?.taskWatchPath ?? this.activeWatchPath()));
  private readonly navigationWorkbenchProject = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.workbenchProject ?? null)
      : this.liveWorkbenchProject());
  private readonly navigationWorkbenchKey = computed(() =>
    this.pinned()
      ? (this.pinnedSnapshot()?.workbenchKey ?? null)
      : this.liveWorkbenchKey());
  /**
   * A Dossier tab wins over task navigation the same way a task tab wins
   * over board scope: leaving the Dossier returns to the project session,
   * returning to it shows the Dossier session again (AGT-2725).
   */
  private readonly navigationContextKey = computed(() => {
    const workbenchKey = this.navigationWorkbenchKey();
    if (workbenchKey) {
      const key = buildWorkbenchContextKey(this.navigationWorkbenchProject(), workbenchKey);
      if (key) return key;
    }
    return buildNavigationContextKey(this.navigationProject(), this.navigationJobKey());
  });
  private readonly contextResolution = computed(() => this.embedded()
    ? { key: this.thread()?.contextKey ?? null, discardedSelection: false }
    : resolveEffectiveContextKey(
      this.navigationContextKey(),
      this.selectedContextKey(),
      this.selectedContextNavigationKey(),
      this.projects(),
      this.contextSessions(),
    ));
  private readonly effectiveSelectionKey = computed(() =>
    this.embedded() ? this.contextKey() : this.contextResolution().discardedSelection ? null : this.selectedContextKey());
  private readonly parsedContext = computed(() => parseOrchestratorContextKey(this.contextResolution().key));

  readonly effectiveProject = computed<string | null>(() =>
    this.parsedContext()?.projectId ?? null);
  readonly effectiveJobId = computed<string | null>(() =>
    this.parsedContext()?.kind !== 'task'
      ? null
      : this.effectiveSelectionKey()
        ? (this.selectedTask()?.id ?? null)
        : this.navigationJobId());
  readonly effectiveJobTitle = computed<string | null>(() =>
    this.parsedContext()?.kind !== 'task'
      ? null
      : this.effectiveSelectionKey()
        ? (this.selectedTask()?.title ?? this.parsedContext()?.taskKey ?? null)
        : (this.navigationJobTitle() ?? this.parsedContext()?.taskKey ?? null));
  readonly effectiveJobKey = computed<string | null>(() =>
    this.parsedContext()?.kind === 'task' ? (this.parsedContext()?.taskKey ?? null) : null);
  readonly effectiveWorkbenchKey = computed<string | null>(() =>
    this.parsedContext()?.kind === 'workbench' ? (this.parsedContext()?.workbenchKey ?? null) : null);
  readonly effectiveJobState = computed<string | null>(() =>
    this.parsedContext()?.kind !== 'task'
      ? null
      : this.effectiveSelectionKey()
        ? (this.selectedTask()?.state ?? null)
        : this.navigationJobState());
  readonly effectiveWatchPath = computed<string | null>(() =>
    this.parsedContext()?.kind !== 'task'
      ? null
      : this.effectiveSelectionKey()
        ? (this.selectedTask()?.watchPath ?? null)
        : this.navigationWatchPath());

  /**
   * Navigation-derived context kind and canonical context key. A task or
   * Dossier (workbench) context needs its canonical key in scope; anything
   * else is the project (board) context. The key mirrors the backend
   * registry shape (`project:<PROJ>` / `workbench:<PROJ>/<KEY>` /
   * `task:<PROJ>/<KEY>`, see OrchestratorContextKey) and the chat body reads
   * and writes through it (see {@link readChat} and the context-aware send
   * in {@link onSubmit}), so a task page, a Dossier, and the board no longer
   * share one history.
   */
  readonly contextKind = computed<'task' | 'workbench' | 'project'>(() => {
    const kind = this.parsedContext()?.kind;
    return kind === 'task' || kind === 'workbench' ? kind : 'project';
  });
  readonly contextKey = computed<string | null>(() => this.contextResolution().key);

  readonly turns = signal<OrchestratorChatTurn[]>([], { equal: sameOrchestratorChatTurns });
  readonly opinionGroups = signal<NonNullable<OrchestratorChatResponse['opinionGroups']>>([], { equal: (a, b) => JSON.stringify(a) === JSON.stringify(b) });
  private readonly projectLookup = inject(ProjectLookupService);
  protected readonly opinions = viewChild(OrchestratorChatOpinionsComponent);
  readonly latestContextReceipt = computed(() =>
    [...this.turns()].reverse().find(turn => turn.role === 'orchestrator' && turn.contextReceipt)?.contextReceipt ?? null);
  readonly loading = signal(false);
  readonly sending = computed(() => {
    const key = this.contextKey();
    return key ? this.chatActivity.pendingContextKeys().has(key) : false;
  });
  readonly turnStream = inject(OrchestratorChatTurnStreamStore);
  readonly liveTurns = computed(() => this.turnStream.turnsFor(this.contextKey()));
  /** CH-6: the context's server-side follow-up queue, shown by the composer and the conversation view. */
  readonly followUps = inject(OrchestratorChatFollowUpStore);
  readonly queuedFollowUps = computed(() => this.followUps.itemsFor(this.contextKey()));
  readonly followUpCapabilities = computed(() => this.followUps.capabilities(this.contextKey(), this.sending()));
  readonly errorMsg = signal<string | null>(null);
  readonly executionContext = signal<ChatExecutionContext | null>(null);
  readonly executionReadiness = signal<ChatExecutionReadiness | null>(null);
  /** Project scope may explicitly omit context once. Task and Dossier scope are mandatory. */
  readonly contextDismissed = signal(false);
  readonly contextAttachments = signal<OrchestratorContextSourceOption[]>([]);
  private readonly assignments = viewChild(AssignmentPanelComponent);
  private readonly contextPicker = viewChild<OrchestratorContextPickerComponent>('contextPicker');
  private readonly attachmentIntake = viewChild(OrchestratorChatAttachmentsDirective);
  private readonly chatRecipient = viewChild(OrchestratorChatRecipientDirective);

  private readonly chatLocation = computed<ComposerLocationContext | null>(() => {
    const thread = this.thread();
    if (!thread) return this.composerContext();
    const project = this.effectiveProject();
    if (thread.kind === 'workbench') {
      return { project, surface: 'Dossier', detail: thread.title, referenceKey: thread.scopeLabel };
    }
    return { project, surface: thread.kind === 'task' ? 'Task' : 'Project', detail: thread.scopeLabel };
  });

  readonly automaticContextPresentation = computed(() => buildContextChipPresentation({
    project: this.effectiveProject(),
    page: this.pageContext(),
    contextKind: this.contextKind(),
    taskKey: this.effectiveJobKey(),
    taskTitle: this.effectiveJobTitle(),
    location: this.chatLocation(),
  }));

  readonly currentTabSource = computed(() =>
    buildCurrentTabSource(this.contextKind(), this.effectiveProject(), this.pageContext()));
  /** Automatic context rides on every task or Dossier turn; project scope may drop it once. */
  readonly automaticContextIncluded = computed(() =>
    this.contextKind() !== 'project' || !this.contextDismissed());

  /**
   * The composer's chip row is the only context surface: the automatic
   * current-tab block plus every explicitly attached source, each with its own
   * estimate. The host used to own a picker row above `<cac-chat>` for this;
   * the library renders it inside the composer since 0.4.1 (CAC-20).
   */
  readonly cacContextAttachments = computed<readonly ChatContextAttachment[]>(() =>
    buildComposerContextAttachments({
      automatic: this.automaticContextPresentation(),
      automaticIncluded: this.automaticContextIncluded() && !this.card.view(),
      automaticMandatory: this.contextKind() !== 'project',
      attachments: this.contextAttachments(),
    }));

  readonly selectedContextAttachmentIds = computed(() =>
    new Set(this.contextAttachments().map(source => source.id)));

  readonly artifactSwitch = new ArtifactSwitch(this.contextKey, () => this.composerModel.effectiveSelection().cliType);
  /** Scope-aware prompt. The composer names no agent - the model selector does. */
  readonly composerPlaceholder = computed(() => composerPlaceholder(this.card.view() ? 'card' : this.contextKind(), this.artifactSwitch.on()));

  private readonly timeline = new OrchestratorThreadTimeline();
  protected readonly card = new CardChat({
    embedded: this.embedded, pageContext: this.pageContext, effectiveJobKey: this.effectiveJobKey,
    contextKey: this.contextKey, turns: this.turns, queued: this.queuedFollowUps, sending: this.sending, loading: this.loading,
    toAgent: () => this.chatRecipient()?.agent() === true,
    submit: event => void this.onSubmit(event), followUp: item => void this.onFollowUp(item),
  }, this.timeline);

  /**
   * Inline event cards interleaved with the chat (Slice B mechanism).
   * Default empty; the data source for the six event kinds (tool-call,
   * watchdog, rate-limit, decision, update, task) lands as a separate
   * task that wires SignalR / endpoint streams into this signal.
   * The `?demoEvents=1` URL flag seeds three sample events for visual
   * review and Playwright regression coverage of the rendering contract.
   */
  readonly events = signal<ChatEvent[]>([]);
  readonly visibleEvents = computed(() => [
    ...this.events(),
    ...this.timeline.events(this.contextKey()),
  ]);

  onModelCommit(selection: ChatModelSelection): void {
    this.composerModel.commit(selection);
  }

  private pollTimer: VisibleIntervalHandle | null = null;
  private detachSessions: (() => void) | null = null;
  private readonly requestSubscription = this.sessionsStore.navigateRequests.subscribe(key => this.onNavigateToContext(key));
  protected readonly composer = viewChild(ChatComponent);
  private readonly composerDrafts = new Map<string, string>();
  private transcriptRevision = 0;
  private appliedTranscriptRevision = 0;
  private readonly turnEnded = this.turnStream.ended.subscribe(turn => this.onTurnEnded(turn));
  private readonly followUpQuestionStored = this.followUps.questionStored.subscribe(contextKey => {
    if (this.contextKey() === contextKey) this.refreshChat(true, false);
  });
  private previousProjectEntryRevision = 0;
  private pendingStandardProjectEntry = false;

  /** Canonical next-gen transcript consumed by `<cac-conversation-view>`. */
  readonly conversationEvents = computed(() => buildOrchestratorConversationEvents(
    this.turns(),
    this.timeline.turns(this.contextKey()),
    this.visibleEvents(),
    this.effectiveProject(),
    this.contextKey() ?? this.effectiveProject() ?? 'orchestrator-chat',
    this.uiPreferences.chatMetadataEnabled(),
    this.liveTurns(), this.opinionGroups(), teamEditorHref(this.projectLookup.workspaceList(), this.effectiveProject()),
  ));

  readonly contextChipText = computed<string | null>(() => {
    const proj = this.effectiveProject();
    if (!proj) return null;
    const page = this.pageContext();
    const tail = page
      ? `${page.pageType} '${page.title}'`
      : this.contextKind() === 'task'
      ? `Task '${this.effectiveJobTitle()}'`
      : this.contextKind() === 'workbench'
      ? `Dossier '${this.automaticContextPresentation().label}'`
      : 'Board';
    return `Context: ${proj} · ${tail}`;
  });

  constructor() {
    // The sidebar Chats panel highlights the session this sheet shows and
    // offers the current navigation scope under "New chat".
    effect(() => {
      const key = this.open() ? this.contextKey() : null;
      const navigationKey = this.navigationContextKey();
      untracked(() => {
        this.sessionsStore.openContextKey.set(key);
        this.sessionsStore.navigationContextKey.set(navigationKey);
      });
    });

    // Session rows can outlive the navigation scope that selected them. The
    // resolver falls back synchronously; this effect also clears stale picker
    // state so subsequent interactions remain on the current navigation key.
    effect(() => {
      const discarded = this.contextResolution().discardedSelection;
      untracked(() => {
        if (!discarded) return;
        this.selectedContextKey.set(null);
        this.selectedContextNavigationKey.set(null);
      });
    });

    // Keep unsent text with its thread. The dock uses its existing
    // single draft as it follows navigation outside Chat.
    let previousComposer: ChatComponent | undefined;
    let previousDraftKey: string | null = null;
    effect(() => {
      const composer = this.composer();
      const draftKey = this.embedded() ? this.thread()?.contextKey ?? null : 'dock';
      if (composer === previousComposer && draftKey === previousDraftKey) return;
      if (previousComposer && previousDraftKey) {
        this.composerDrafts.delete(previousDraftKey);
        if (previousComposer.draftText.trim()) this.composerDrafts.set(previousDraftKey, previousComposer.draftText);
      }
      if (composer && draftKey) composer.draftText = this.composerDrafts.get(draftKey) ?? '';
      previousComposer = composer;
      previousDraftKey = draftKey;
    });
    receiveComposerHandoff(this.composer, this.open);

    // MC-2: reload when the *effective context* changes — pinning freezes
    // the scope, so following the effective value (not the raw picker)
    // keeps a pinned sheet on its frozen thread while nav moves on. We track
    // contextKey() (not just the project) so navigating between the board and
    // a task in the same project — a project↔task context switch that leaves
    // effectiveProject() unchanged — still swaps the visible transcript.
    effect(() => {
      const proj = this.effectiveProject();
      const key = this.contextKey();
      untracked(() => this.contextDigestState.selectContext(key));
      const open = this.open();
      this.appliedTranscriptRevision = ++this.transcriptRevision;
      if (open && key) {
        this.turns.set([]);
        this.executionContext.set(null);
        this.executionReadiness.set(null);
        this.errorMsg.set(null);
        untracked(() => {
          if (this.embedded()) this.contextActionsOpen.set(false);
          this.contextDigestState.load(key, false);
          if (proj) this.refresh(false);
          if (proj && key !== 'global') this.followUps.load(key);
        });
      }
    });

    // Context exclusion is a one-message project override. Navigating to a
    // different scope clears it, while task scope remains mandatory.
    effect(() => {
      this.contextKey();
      this.pageContext();
      untracked(() => {
        if (this.contextDismissed()) this.contextDismissed.set(false);
        if (this.contextAttachments().length > 0) this.contextAttachments.set([]);
        this.contextPicker()?.close();
      });
    });

    effect(() => {
      const jobId = this.effectiveJobId();
      const watchPath = this.effectiveWatchPath();
      untracked(() => this.taskPlanState.select(jobId, watchPath));
    });

    /**
     * Sync activeProject from the host's preferred project. We `untracked`
     * the read of activeProject so this effect only fires when preferred
     * or the project list changes — otherwise picking a project in the
     * combobox would re-trigger the effect and snap the selection back
     * to the host's preferred project on every user pick.
     */
    effect(() => {
      const preferred = this.preferredProject();
      const projects = this.projects();
      untracked(() => {
        // MC-2: a pinned sheet ignores navigation — do not let the host's
        // preferred project snap the frozen scope back.
        if (this.pinned()) return;
        if (!preferred) {
          if (this.activeProject() == null && projects.length > 0) {
            this.activeProject.set(projects[0]);
          }
          return;
        }
        if (projects.includes(preferred) && preferred !== this.activeProject()) {
          this.activeProject.set(preferred);
        }
      });
    });
    effect(() => {
      const request = this.requestedProject();
      if (request) untracked(() => {
        this.setActiveProject(request.projectName);
        this.projectRequestHandled.emit(request);
      });
    });

    effect(() => {
      if (this.embedded() || !this.sessionsStore.openRequest()) return;
      untracked(() => {
        const key = this.sessionsStore.consumeOpenRequest();
        if (key) this.openChatContext(key);
      });
    });

    // The standard project entry can open chat once. Ordinary navigation
    // closes the dock and does not issue another project-entry event.
    effect(() => {
      if (this.embedded()) return;
      const entryRevision = this.projectEntryRevision();
      const context = this.composerContext();
      const openOnEntry = this.uiPreferences.openProjectChatOnEntry();
      untracked(() => {
        if (entryRevision !== this.previousProjectEntryRevision) {
          this.previousProjectEntryRevision = entryRevision;
          this.pendingStandardProjectEntry = true;
        }
        if (!this.pendingStandardProjectEntry || !context) return;
        this.pendingStandardProjectEntry = false;

        const eligibleSurface = context.surface === 'Board'
          || context.surface === 'Overview'
          || context.surface === 'Project Overview';
        if (!eligibleSurface || !context.project || !openOnEntry || this.pinned()) return;
        if (!this.projects().includes(context.project)) return;
        this.setActiveProject(context.project);
        this.show();
      });
    });

  }

  /**
   * MC-2: pin freezes the current navigation context; unpin resumes
   * following navigation. Pinning snapshots the live scope so the badge,
   * context menu, and chat body all stay on it. Unpinning snaps the project back to
   * the host's current preferred project because the preferred-sync effect
   * only fires on an input change — without this nudge an unpinned sheet
   * would keep the frozen project until the operator next navigated.
   */
  togglePin(): void {
    if (this.pinned()) {
      this.pinned.set(false);
      this.pinnedSnapshot.set(null);
      const preferred = this.preferredProject();
      if (preferred && this.projects().includes(preferred)) {
        this.activeProject.set(preferred);
      }
      return;
    }
    this.pinnedSnapshot.set({
      project: this.activeProject(),
      jobId: this.activeJobId(),
      jobTitle: this.activeJobTitle(),
      jobKey: this.activeJobKey(),
      jobState: this.activeJobState(),
      watchPath: this.activeWatchPath(),
      workbenchProject: this.liveWorkbenchProject(),
      workbenchKey: this.liveWorkbenchKey(),
    });
    this.pinned.set(true);
  }

  ngOnInit(): void {
    // Slow poll: the chat history only changes when the user sends a
    // message (which we already refresh after) or when something else
    // appends a turn. 30s keeps the UI honest without burning quota; a running turn replays its events.
    this.pollTimer = setVisibleInterval(() => {
      this.turnStream.replayRunning();
      const key = this.contextKey();
      if (key && this.queuedFollowUps().length > 0) this.followUps.load(key);
      if (!this.sending() && this.open() && this.effectiveProject() && !this.loading()) {
        this.refresh(true);
      }
    }, 30_000);
    // Active and queued managed turns remain visible even while the panel is
    // closed. The shared store refreshes on SignalR and keeps a bounded poll
    // as the convergence fallback for the always-present shell indicator.
    this.detachSessions = this.sessionsStore.attach();

    this.maybeSeedDemoEvents();
  }

  /**
   * `?demoEvents=1` on the URL seeds three sample event cards so the
   * Slice B rendering contract can be reviewed visually and pinned by
   * Playwright before the live data source lands. No-op without the
   * flag, so production callers see an empty events list as designed.
   */
  private maybeSeedDemoEvents(): void {
    if (typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    if (params.get('demoEvents') !== '1') return;
    void import('./orchestrator-side-sheet.lazy').then(({ buildDemoEvents }) => {
      this.events.set(buildDemoEvents(Date.now()));
    });
  }

  ngOnDestroy(): void {
    if (this.pollTimer != null) clearVisibleInterval(this.pollTimer);
    this.pollTimer = null;
    this.detachSessions?.();
    this.detachSessions = null;
    this.requestSubscription.unsubscribe();
    this.turnEnded.unsubscribe();
    this.followUpQuestionStored.unsubscribe();
  }

  show(): void { this.panelState.setOpen(true); }
  hide(): void {
    this.contextActionsOpen.set(false);
    this.panelState.setOpen(false);
  }
  toggleContextActions(): void {
    this.contextActionsOpen.update(open => !open);
  }
  closeContextActions(): void {
    this.contextActionsOpen.set(false);
  }

  /** Header affordance: the session list lives in the left sidebar Chats panel. */
  openChatsPanel(): void {
    this.contextActionsOpen.set(false);
    this.studioPanels.open('chats');
  }
  toggle(): void {
    if (this.open()) {
      this.hide();
    } else {
      this.show();
    }
  }

  setActiveProject(proj: string): void {
    // MC-2: the picker is inert while pinned — the frozen scope wins until
    // the operator unpins.
    if (this.pinned()) return;
    this.selectedContextKey.set(null);
    this.selectedContextNavigationKey.set(null);
    if (proj === this.activeProject()) return;
    this.activeProject.set(proj);
  }

  selectChatContext(contextKey: string): void {
    this.selectedContextNavigationKey.set(this.navigationContextKey());
    this.selectedContextKey.set(contextKey);
    this.sessionsStore.markSeen(contextKey);
    this.contextActionsOpen.set(false);
  }

  /**
   * Open one context from the sidebar Chats panel, either an existing session
   * row or a "New chat" scope. The current navigation scope is opened by
   * following navigation, so a later tab switch keeps behaving as before.
   */
  openChatContext(contextKey: string): void {
    this.show();
    if (contextKey === this.navigationContextKey()) {
      this.selectedContextKey.set(null);
      this.selectedContextNavigationKey.set(null);
      this.sessionsStore.markSeen(contextKey);
      this.contextActionsOpen.set(false);
      return;
    }
    this.selectChatContext(contextKey);
  }

  onNavigateToContext(contextKey: string): void {
    this.selectedContextKey.set(null);
    this.selectedContextNavigationKey.set(null);
    this.contextActionsOpen.set(false);
    this.navigateToContext.emit(contextKey);
  }
  private refreshContextSessions(): void {
    this.sessionsStore.refresh();
  }

  refreshCurrentContext(): void {
    const key = this.contextKey();
    if (!key || this.contextDigestState.refreshing()) return;
    this.contextDigestState.load(key, true);
    if (this.effectiveProject()) this.refreshChat(false, false);
    this.refreshContextSessions();
  }

  selectProjectTab(proj: string): void {
    this.setActiveProject(proj);
  }

  /** OrchestratorPanelStateService persists the width to localStorage and clamps it within [360, min(1100, 96vw)]. */
  startResize(event: MouseEvent): void {
    dragPanelWidth(event, this.panelWidth(), width => this.panelState.setWidth(width));
  }

  onOpenSettings(): void {
    this.openSettings.emit();
  }

  toggleNextMessageContext(): void {
    if (this.contextKind() !== 'project') return;
    this.contextDismissed.update(dismissed => !dismissed);
  }

  setNextMessageContextIncluded(included: boolean): void {
    if (this.contextKind() !== 'project') return;
    this.contextDismissed.set(!included);
  }

  addContextAttachment(source: OrchestratorContextSourceOption): void {
    if (source.reference.projectId !== this.effectiveProject()) return;
    this.contextAttachments.update(current => current.some(item => item.id === source.id)
      ? current
      : [...current, source]);
  }

  removeContextAttachment(id: string): void {
    this.contextAttachments.update(current => current.filter(item => item.id !== id));
  }

  /** The composer's `+` affordance opens the host-owned source picker popover. */
  requestContextAttachment(): void {
    this.contextPicker()?.show();
  }

  /**
   * The library gives every chip the same remove button. Removing the
   * automatic chip means "leave the current tab out of the next message",
   * which project scope honours and task scope deliberately ignores.
   */
  onContextAttachmentRemoved(id: string): void {
    if (id === AUTOMATIC_CONTEXT_ATTACHMENT_ID) {
      this.setNextMessageContextIncluded(false);
      return;
    }
    this.removeContextAttachment(id);
  }

  onOpenVerboseDebug(): void {
    const jobId = this.effectiveJobId();
    const watchPath = this.effectiveWatchPath();
    if (!jobId || !watchPath) return;
    this.openVerboseDebug.emit({ jobId, watchPath, jobTitle: this.effectiveJobTitle() });
  }

  /**
   * MC-2 (Concept §4): read the transcript for the *current navigation
   * context*, not just the project. On a task page the sheet reads the
   * `task:<PROJ>/<KEY>` thread; on the board it reads `project:<PROJ>`, which
   * the backend resolves to the same canonical per-project log the plain
   * project route serves. Callers only reach this method after the shared
   * resolver has produced a valid canonical key.
   */
  private readChat(key: string) {
    return this.jobService.getOrchestratorChatByContext(key);
  }

  refresh(silent = false): void {
    this.refreshChat(silent, true);
  }

  private refreshChat(silent: boolean, reconcileMissingSession: boolean): void {
    if (!this.effectiveProject()) return;
    const key = this.contextKey();
    if (!key) {
      this.errorMsg.set('This chat context is unavailable. Return to a project or task, then try again.');
      return;
    }
    const revision = ++this.transcriptRevision;
    const stale = () => this.contextKey() !== key || revision < this.appliedTranscriptRevision;
    if (!silent) this.loading.set(true);
    this.readChat(key).subscribe({
      next: (resp) => {
        if (stale()) return;
        this.appliedTranscriptRevision = revision;
        this.turns.set(resp.turns ?? []);
        this.timeline.reconcile(key, resp.turns ?? []);
        this.opinionGroups.set(resp.opinionGroups ?? []);
        this.executionContext.set(resp.executionContext ?? null);
        this.executionReadiness.set(resp.executionReadiness ?? null);
        this.errorMsg.set(null);
        if (reconcileMissingSession
          && !this.contextSessions().some((session) => session.contextKey === key)) {
          this.refreshContextSessions();
        }
        this.loading.set(false);
      },
      error: (err) => {
        if (stale()) return;
        this.appliedTranscriptRevision = revision;
        const message = orchestratorContextErrorMessage(err, 'Failed to load orchestrator chat');
        this.errorMsg.set(message);
        this.executionReadiness.set({ ready: false, code: 'readiness-unavailable',
          reason: 'Chat readiness could not be checked. Refresh to try again.' });
        this.loading.set(false);
      }
    });
  }

  /**
   * Slice E: lookup table from inline event card id to the job it was
   * filed for. Populated when a `/bug ...` directive succeeds; consumed
   * by {@link onChatEventAction} to open the detail panel of that job
   * without parsing the rendered markdown back out.
   */
  private readonly bugEventTargets = new Map<string, { jobId: string; watchPath: string }>();

  async onSubmit(event: ChatSubmitEvent, choice?: ChoiceBody): Promise<void> {
    const withOpinion = this.opinions()?.asking === true;
    if (!withOpinion && (this.assignments()?.command(event.text) || this.opinions()?.command(event))) return;
    if (this.loading() || this.executionReadiness()?.ready === false) return;
    const proj = this.effectiveProject();
    if (!proj) return;
    // Snapshot once so a navigation change during the request cannot split
    // the send and its reconciliation read across two histories.
    const contextKey = this.contextKey();
    if (!contextKey) {
      this.errorMsg.set('This chat context is unavailable. Return to a project or task, then try again.');
      return;
    }
    const images = event.attachments ?? [];
    const text = chatMessageText(event.text, images.length);
    if (!text) return;

    if (/^\/(bug|grant|revoke)(?:\s|$)/.test(text)) {
      const { handleComposerDirective } = await import('./orchestrator-side-sheet.lazy');
      handleComposerDirective(text, proj, contextKey, this.watchPaths(), this.jobService, this.timeline,
        this.bugEventTargets, this.chatActivity, error => {
          if (this.contextKey() !== contextKey) return;
          if (error) this.errorMsg.set(error);
          else this.refreshChat(true, true);
        });
      return;
    }

    if (this.card.takeForAgent(contextKey, text, images.length)) return;

    // Render the user's turn immediately so the chat doesn't sit silent
    // until the first step arrives: 20 turns measured on 6-7 December 2026 (studio-chat-claude-code-parity,
    // Measurements) answered after a median 9.1 s (3.3 to 35.7 s, up to 26.2 s of it queue; run median 6.3 s).
    const localTurn: OptimisticOrchestratorChatTurn = {
      id: `local:${Date.now()}`, ts: new Date().toISOString(), role: 'user', text,
      pending: true, afterTurnId: this.timeline.afterTurnId(contextKey, this.turns()),
      localAttachments: images.map(({ alt, previewUrl }) => ({ alt, previewUrl })) };
    const send = this.composeSend(contextKey, text, choice, images);
    this.timeline.updateTurns(contextKey, current => [...current, localTurn]);
    this.chatActivity.start(contextKey);
    const fail = (err: unknown, fallback: string) => {
      this.chatActivity.finish(contextKey);
      this.refreshContextSessions();
      const message = orchestratorContextErrorMessage(err, fallback);
      this.timeline.updateTurns(contextKey, turns =>
        turns.map(turn => turn === localTurn ? { ...turn, pending: false, errorMessage: message } : turn));
    };
    const sent = await send.catch((err: unknown) => fail(err, 'Failed to attach the images'));
    if (!sent) return;
    const request: Observable<{ turnId?: string | null }> = withOpinion
      ? this.jobService.askWithSecondOpinion(contextKey, sent.body) : this.jobService.sendOrchestratorChatByContext(contextKey, sent.body);
    request.subscribe({
      next: ({ turnId }) => {
        sent.accepted();
        if (turnId) {
          this.timeline.updateTurns(contextKey, turns =>
            turns.map(turn => turn === localTurn ? { ...turn, streamId: turnId } : turn));
          this.turnStream.begin(contextKey, turnId);
        } else {
          // AGT-5103: no giver, so no turn started. The chat shows why.
          this.chatActivity.finish(contextKey);
          this.timeline.updateTurns(contextKey, turns => turns.filter(turn => turn !== localTurn));
          if (this.contextKey() === contextKey) this.opinions()?.notStarted(text);
        }
      },
      error: (err) => fail(err, 'Failed to send'),
    });
  }

  /** CH-6 and TM-12: a message typed during a turn is queued, or with `steer` handed into the running turn's
   *  CLI session, with the same body a send carries. Commands and directives still run at once. */
  async onFollowUp(item: ChatQueuedFollowUp, steer = false, choice?: ChoiceBody): Promise<void> {
    const contextKey = this.contextKey();
    const text = chatMessageText(item.text, item.attachments?.length ?? 0);
    if (!contextKey || !text) return;
    if (this.assignments()?.command(text) || this.opinions()?.command({ text, attachments: [...item.attachments ?? []] })) return;
    if (/^\/(bug|grant|revoke)(?:\s|$)/.test(text)) {
      await this.onSubmit({ text, attachments: [] });
      return;
    }
    if (this.card.takeForAgent(contextKey, text, item.attachments?.length ?? 0)) return;
    const sent = await this.composeSend(contextKey, text, choice, item.attachments).catch((err: unknown) =>
      void this.errorMsg.set(orchestratorContextErrorMessage(err, 'Failed to attach the images')));
    if (!sent) return;
    this.followUps[steer ? 'steer' : 'queue'](contextKey, item, sent.body);
    sent.accepted();
  }

  /**
   * Snapshot the composer's context (navigation, explicit sources, model)
   * into one send body before any await. Task and Dossier scope ride on every
   * turn; project scope may leave it out once. `accepted` clears those
   * one-message choices once the body has gone out.
   */
  private async composeSend(contextKey: string, text: string, choice?: ChoiceBody,
    images: readonly ChatDraftAttachment[] = []) {
    const included = this.automaticContextIncluded();
    const focus = included && this.card.view()?.focus !== null ? this.cardFocus.focusOf(this.effectiveJobKey()) : null;
    const project = this.effectiveProject();
    const selection = this.composerModel.sendSelection();
    const snapshot = {
      contextKey, text, ...choice, capturedAt: new Date(),
      navigation: included ? {
        activeJobId: this.effectiveJobId(), activeTaskKey: this.effectiveJobKey(),
        activeJobTitle: this.effectiveJobTitle(), activeJobState: this.effectiveJobState(),
        pageContext: this.pageContext(), observedSurface: this.chatLocation()?.surface ?? null,
        affectedComponent: focus && this.cardFocus.label(),
      } : null,
      explicitReferences: this.contextAttachments().map(source => ({ ...source.reference })),
      cliType: selection?.cliType || null, model: selection?.model || null, thinkingLevel: selection?.thinkingLevel ?? null,
      selectionSource: this.composerModel.selectionSource(), recipient: this.chatRecipient()?.forSend(), artifact: this.artifactSwitch.on(),
      focus: this.card.view()?.focus,
    };
    const resetsInclusion = this.contextKind() === 'project' && !included;
    const body = (await import('./orchestrator-side-sheet.lazy')).buildChatSendBody(snapshot);
    if (images.length > 0 && project) body.attachments = await this.attachmentIntake()?.uploadImages(project, images);
    const accepted = () => {
      this.chatRecipient()?.sent();
      if (focus) this.cardFocus.recordQuestion(focus, text);
      if (this.contextKey() === contextKey) {
        if (resetsInclusion) this.contextDismissed.set(false);
        this.contextAttachments.set([]);
      }
      this.refreshContextSessions();
    };
    return { body, accepted };
  }

  /** CH-9 and AGT-5102: an option click (an answer, or a handover confirmation) goes out as the next user message. */
  onOptionChosen(choice: QuestionChoice): void {
    const reply = chosenReply(this.turns(), choice);
    if (reply) void (this.sending() ? this.onFollowUp(reply.message, false, reply.body) : this.onSubmit(reply.message, reply.body));
  }

  /** A streamed turn ended: its stored reply replaces the streamed text (CH-3). */
  private onTurnEnded(turn: LiveChatTurn): void {
    this.refreshContextSessions();
    this.timeline.updateTurns(turn.contextKey, local => settleLocalTurns(turn, local));
    if (this.contextKey() === turn.contextKey) this.refreshChat(true, false);
  }

  /** The button of an inline event: start a round on the card, or open the task `/bug` filed in the same tab. */
  onChatEventAction(action: { eventId: string }): void {
    if (this.card.startRound(action.eventId)) return;
    const target = this.bugEventTargets.get(action.eventId);
    if (target) this.openJobDetail.emit(target);
  }

  hasChatEventAction(eventId: string): boolean {
    return this.bugEventTargets.has(eventId) || this.card.offersRound(eventId);
  }
}
