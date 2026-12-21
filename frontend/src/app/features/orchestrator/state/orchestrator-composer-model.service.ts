import { Injectable, computed, inject, signal } from '@angular/core';
import type { ChatModelControl, ChatModelSelection } from 'coding-agent-chat/core';
import { CliCatalogStore } from '../../cli';
import type { CliModelInfo } from '../../cli';
import { TaskService } from '../../../services/task.service';
import type { ChatModelAllowList } from '../models/orchestrator.model';
import {
  allowListEntry,
  allowedCatalog,
  composerCliOptions,
  isCatalogCli,
  modelAllowed,
  normalizeChatCli,
  resolveComposerSelection,
} from './orchestrator-composer-model.util';

/**
 * Workspace-persistent model choice for the canonical Orchestrator composer.
 * The backend chat model allow-list (CH-10, decision CH-D4) decides which
 * CLIs, models and efforts the picker offers, so the picker and the send
 * path never disagree. Catalogue facts come from the live CLI catalogues.
 */
@Injectable({ providedIn: 'root' })
export class OrchestratorComposerModelService {
  private readonly catalogStore = inject(CliCatalogStore);
  private readonly tasks = inject(TaskService);
  private readonly explicitSelection = signal<ChatModelSelection | null>(null);
  private readonly allowList = signal<ChatModelAllowList | null>(null);
  /** The CLI whose catalogue the picker last asked for. */
  private readonly catalogCli = signal<string | null>(null);
  private allowListRequested = false;
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);

  readonly effectiveSelection = computed<ChatModelSelection>(() =>
    resolveComposerSelection(this.allowList(), this.explicitSelection()));

  readonly catalog = computed<readonly CliModelInfo[]>(() => {
    const cli = this.catalogCli() ?? this.effectiveSelection().cliType;
    return allowedCatalog(this.allowList(), cli, isCatalogCli(cli) ? this.catalogStore.modelsFor(cli) : []);
  });

  readonly selectionSource = computed<'explicit' | 'inherited'>(() => {
    const explicit = this.explicitSelection();
    return explicit && modelAllowed(allowListEntry(this.allowList(), explicit.cliType), explicit.model)
      ? 'explicit'
      : 'inherited';
  });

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

  commit(selection: ChatModelSelection): void {
    const list = this.allowList();
    if (!modelAllowed(allowListEntry(list, selection.cliType), selection.model)) return;
    this.explicitSelection.set(resolveComposerSelection(list, selection));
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
