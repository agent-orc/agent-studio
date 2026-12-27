import { Injectable, computed, inject, signal } from '@angular/core';
import type { ChatModelControl, ChatModelSelection } from 'coding-agent-chat/core';
import { CliCatalogStore } from '../../cli';
import type { CliModelInfo } from '../../cli';
import { TaskService } from '../../../services/task.service';
import type { ChatModelAllowList, ChatModelRoute } from '../models/orchestrator.model';
import {
  allowedCatalog,
  composerCliOptions,
  composerModelSource,
  isCatalogCli,
  normalizeChatCli,
  resolveComposerSelection,
  sameSelection,
} from './orchestrator-composer-model.util';

/**
 * Model choice of the canonical Orchestrator composer (AGT-5166, owner
 * decision E2). A chat runs on the addressed member's chat model, or the
 * allow-list default; the person can switch the model for the open
 * conversation only. The switch is stored with the conversation on the
 * backend, so another conversation, new or old, keeps its own model. The
 * backend chat model allow-list (CH-10) decides which CLIs, models and
 * efforts the picker offers, so the picker and the send path never disagree.
 */
@Injectable({ providedIn: 'root' })
export class OrchestratorComposerModelService {
  private readonly catalogStore = inject(CliCatalogStore);
  private readonly tasks = inject(TaskService);
  /** Context key of the open conversation; null while the sheet is closed. */
  private readonly conversation = signal<string | null>(null);
  /** Each conversation's switch as stored on the backend; a missing key has not been read yet. */
  private readonly switches = signal<Readonly<Record<string, ChatModelSelection | null>>>({});
  private readonly member = signal<{ route: ChatModelRoute | null; name: string | null }>({ route: null, name: null });
  private readonly allowList = signal<ChatModelAllowList | null>(null);
  /** The CLI whose catalogue the picker last asked for. */
  private readonly catalogCli = signal<string | null>(null);
  private allowListRequested = false;
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  private readonly explicitSelection = computed<ChatModelSelection | null>(() => {
    const key = this.conversation();
    return key ? this.switches()[key] ?? null : null;
  });

  readonly effectiveSelection = computed<ChatModelSelection>(() =>
    resolveComposerSelection(this.allowList(), this.explicitSelection(), this.member().route));

  /** Where {@link effectiveSelection} comes from; the hint under the composer names it. */
  readonly source = computed(() => composerModelSource(this.allowList(), this.explicitSelection(), this.member().route));

  /** Display name of the member whose chat model applies, or null for the Studio chat. */
  readonly memberName = computed(() => this.member().route ? this.member().name : null);

  readonly catalog = computed<readonly CliModelInfo[]>(() => {
    const cli = this.catalogCli() ?? this.effectiveSelection().cliType;
    return allowedCatalog(this.allowList(), cli, isCatalogCli(cli) ? this.catalogStore.modelsFor(cli) : []);
  });

  readonly selectionSource = computed<'explicit' | 'inherited'>(() =>
    this.source() === 'conversation' ? 'explicit' : 'inherited');

  /**
   * The model a send carries: the conversation's switch only. Without one
   * the backend resolves the member's chat model or the default itself, so
   * a member it resolves differently from the preview still gets its model.
   */
  readonly sendSelection = computed<ChatModelSelection | null>(() =>
    this.source() === 'conversation' ? this.effectiveSelection() : null);

  readonly control = computed<ChatModelControl>(() => ({
    // Keep the complete task-agent CLI vocabulary visible. A CLI that is not
    // on the allow-list explains the host policy instead of disappearing as
    // if quota or availability detection failed.
    cliOptions: composerCliOptions(this.allowList()),
    cliType: this.effectiveSelection().cliType || null,
    model: this.effectiveSelection().model || null,
    thinkingLevel: this.effectiveSelection().thinkingLevel,
    catalog: this.catalog(),
    catalogLoading: this.loading(),
    catalogError: this.error(),
  }));

  constructor() {
    this.loadAllowList();
  }

  /** The sheet shows the conversation of `contextKey`; its stored switch is read once. */
  openConversation(contextKey: string | null): void {
    this.conversation.set(contextKey);
    if (!contextKey || contextKey in this.switches()) return;
    this.storeSwitch(contextKey, null);
    this.tasks.getOrchestratorChatModelOverride(contextKey).subscribe({
      // A switch made while the read was in flight wins.
      next: response => {
        if (this.switches()[contextKey] === null) this.storeSwitch(contextKey, response?.override ?? null);
      },
      // Without the stored switch the backend still applies it to a send without a model.
      error: () => this.error.set('Could not load the model of this conversation.'),
    });
  }

  /** The member the next message goes to and its chat model; null route for the Studio chat. */
  setMember(route: ChatModelRoute | null, name: string | null): void {
    const current = this.member();
    if (current.name === name && current.route?.cliType === route?.cliType && current.route?.model === route?.model
      && current.route?.thinkingLevel === route?.thinkingLevel) return;
    this.member.set({ route, name });
  }

  /**
   * Switch the open conversation. Choosing what the member or the default
   * would run clears the switch, so the conversation follows the member again.
   */
  commit(selection: ChatModelSelection): void {
    const key = this.conversation();
    const list = this.allowList();
    const resolved = resolveComposerSelection(list, selection);
    if (!key || !list || composerModelSource(list, selection, null) !== 'conversation') return;
    const inherited = resolveComposerSelection(list, null, this.member().route);
    this.save(key, sameSelection(resolved, inherited) ? null : resolved);
  }

  /** Back to the member's chat model, or the default, for the open conversation. */
  resetToMember(): void {
    const key = this.conversation();
    if (key && this.explicitSelection()) this.save(key, null);
  }

  requestCatalog(cliType?: string | null, refresh = false): void {
    const cli = normalizeChatCli(cliType || this.effectiveSelection().cliType);
    if (cli) this.catalogCli.set(cli);
    this.loadAllowList();
    if (!isCatalogCli(cli)) return;
    this.loading.set(true);
    this.error.set(null);
    const request = refresh
      ? this.catalogStore.refresh(cli)
      : this.catalogStore.ensure(cli);
    request.subscribe({
      next: () => this.loading.set(false),
      error: () => {
        this.loading.set(false);
        this.error.set('Could not load the model catalogue.');
      },
    });
  }

  private save(contextKey: string, selection: ChatModelSelection | null): void {
    const previous = this.switches()[contextKey] ?? null;
    this.storeSwitch(contextKey, selection);
    this.error.set(null);
    this.tasks.setOrchestratorChatModelOverride(contextKey, selection).subscribe({
      error: () => {
        if (this.switches()[contextKey] === selection) this.storeSwitch(contextKey, previous);
        this.error.set('Could not switch the model of this conversation.');
      },
    });
  }

  private storeSwitch(contextKey: string, selection: ChatModelSelection | null): void {
    this.switches.update(current => ({ ...current, [contextKey]: selection }));
  }

  private loadAllowList(): void {
    if (this.allowListRequested) return;
    this.allowListRequested = true;
    this.tasks.getOrchestratorChatModelAllowList().subscribe({
      next: list => this.allowList.set(Array.isArray(list?.entries) && list.default ? list : null),
      error: () => {
        // A later picker open asks again; until then sends carry no model
        // and the backend applies its default.
        this.allowListRequested = false;
        this.error.set('Could not load the chat model allow-list.');
      },
    });
  }
}
