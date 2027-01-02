import { DestroyRef, Injectable, computed, effect, inject, linkedSignal, signal, untracked } from '@angular/core';
import {
  EMPTY_CODE_LOCATION, codeLineToken, readTaskCodeLocation, withTaskCodeLocation,
  type CodeLineRef, type TaskCodeLocation,
} from '../../../../core/navigation/task-code-route';
import { codeTailOfTask } from '../../../../core/navigation/task-detail-pane';
import { routeSegmentOf } from '../../../../core/navigation/url-hash.util';
import { CardFocusService } from '../../../../services/card-focus.service';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import type { CardSelection } from '../../../../models/card-focus.model';
import { GitPaneService } from '../../services/git-pane.service';
import { CardFocusService as CardChatFocusService } from '../../state/card-focus.service';
import { CodeStructureService } from './code-structure/code-structure.service';
import { fileMark, filterFiles, firstFileToOpen, previewKindOf, type CodeArea } from './code-files.model';
import { parseFileDiff, rowIndexOf, wholeFileRows, type CodeRow } from './code-rows.model';
import { buildCodeTree, filesInTreeOrder } from './code-tree.model';

export type CodeMode = TaskCodeLocation['mode'];

const MODE_LABELS: Readonly<Record<CodeMode, string>> = {
  changes: 'Changes', whole: 'Whole file', preview: 'Preview',
};

/** Key in the history entry for the file the tab opened by itself. */
const OPENED_FILE = 'codeOpenedFile';

/**
 * What the Code tab shows: the place its address names, joined with the files
 * and texts `GitPaneService` loads. The address is the only store of the view,
 * the file, the line and the mode, so a reload shows the same place.
 */
@Injectable()
export class CodeBrowserState {
  private readonly git = inject(GitPaneService);
  /** The selected line and the questions sent about it. */
  private readonly cardFocus = inject(CardFocusService);
  /** What the chat beside the card names and the server checks. */
  private readonly chatFocus = inject(CardChatFocusService);
  private readonly structure = inject(CodeStructureService);

  private readonly taskSource = signal<() => string>(() => '');
  /** Key of the card the browser shows. */
  readonly task = computed(() => this.taskSource()());
  readonly query = signal('');
  readonly area = signal<CodeArea | null>(null);

  /** The list and the open file fill the window. */
  readonly maximized = signal(false);

  private readonly _location = linkedSignal<string, TaskCodeLocation>({
    source: this.task,
    computation: task => locationOf(task),
  });
  readonly location = this._location.asReadonly();
  readonly view = computed(() => this.location().view);

  readonly files = this.git.files;
  /** The part the list is limited to, or null for every file. */
  readonly part = computed(() => this.view() === 'files' ? this.location().part : null);
  readonly partName = computed(() => this.structure.view()?.parts.find(part => part.id === this.part())?.name ?? null);
  /** The files of the chosen part. An unknown part limits nothing; while it is read, the list stays empty. */
  readonly listedFiles = computed(() => {
    const structure = this.structure.view();
    if (!this.part() || this.structure.failed() || (structure && !this.partName())) return this.files();
    const paths = new Set(structure?.files.filter(file => file.part === this.part()).map(file => file.path));
    return this.files().filter(file => paths.has(file.path));
  });
  readonly path = this.git.selectedDiffPath;
  readonly file = computed(() => this.files().find(file => file.path === this.path()) ?? null);
  readonly foundFiles = computed(() => filterFiles(this.listedFiles(), this.query(), this.area()));
  readonly tree = computed(() => buildCodeTree(this.foundFiles()));

  /** The files "Previous file" and "Next file" walk: the found ones while the open file is among them. */
  private readonly walk = computed(() => {
    const found = filesInTreeOrder(this.tree());
    return found.includes(this.path() ?? '') ? found : filesInTreeOrder(buildCodeTree(this.files()));
  });
  readonly position = computed(() => ({ index: this.walk().indexOf(this.path() ?? ''), count: this.walk().length }));

  readonly modes = computed<readonly { value: CodeMode; label: string; testid: string }[]>(() => {
    const file = this.file();
    const mark = file && fileMark(file);
    if (!file || mark === 'deleted' || file.binary) return [];
    const modes: CodeMode[] = ['changes'];
    if (mark !== 'new' || file.truncated) modes.push('whole');
    if (previewKindOf(file.path)) modes.push('preview');
    return modes.length > 1
      ? modes.map(value => ({ value, label: MODE_LABELS[value], testid: `code-mode-${value}` })) : [];
  });
  readonly mode = computed<CodeMode>(() => {
    const wanted = this.location().mode;
    return this.modes().some(mode => mode.value === wanted) ? wanted : 'changes';
  });

  private readonly diff = computed(() => parseFileDiff(this.git.diffText()));
  readonly rows = computed<readonly CodeRow[]>(() => {
    if (this.mode() === 'changes') return this.diff().rows;
    const content = this.git.fileContent();
    return content === null ? [] : wholeFileRows(content, this.diff().rows);
  });

  readonly loading = computed(() => this.mode() === 'changes'
    ? this.git.diffState() === 'loading' || this.git.diffState() === 'idle'
    : !this.git.fileError() && !this.git.fileIsBinary() && this.git.fileContent() === null);
  readonly failed = computed(() => this.mode() === 'changes'
    ? this.git.diffState() === 'error' : this.git.fileError() !== null);
  /** Why there are no lines to show, in one sentence. */
  readonly reason = computed<string | null>(() => {
    if (this.loading()) return null;
    if (this.mode() === 'changes') {
      if (this.rows().some(row => row.kind === 'line')) return null;
      if (this.file()?.binary) return 'This is a binary file, so there is no text to show.';
      return sentence(this.git.diffReason()) ?? this.diff().reason ?? 'There is no change to show for this file.';
    }
    if (this.git.fileIsBinary()) return 'This is a binary file, so there is no text to show.';
    return sentence(this.git.fileError());
  });

  /** The commit whose text the code area shows; null for the working tree. */
  readonly sourceCommit = computed(() => {
    if (this.git.viewMode() === 'worktree') return null;
    const change = this.git.change();
    const removed = this.location().line?.side === 'old';
    return this.git.selectedCommitSha() ?? (removed ? change?.baseSha : change?.headSha) ?? null;
  });
  /**
   * The file the person chose: in the list, with a line, or with an address that
   * names it. The address also names a file the tab opened by itself; the history
   * entry marks that one, so a reload does not turn it into a choice.
   */
  private readonly chosen = linkedSignal<string, string | null>({
    source: this.task,
    computation: () => chosenInHistory(untracked(this.location).path),
  });
  /**
   * The file or line the chat asks about: only what the person chose. The server
   * reads a line at a commit of the card, so a removed line and a line of the
   * working tree count as their file.
   */
  private readonly chatSelection = computed<CardSelection | null>(() => {
    const { view, path, line } = this.location();
    if (view !== 'files' || !path || path !== this.path() || path !== this.chosen()) return null;
    const commit = this.sourceCommit();
    return line?.side === 'new' && commit
      ? { kind: 'line', path, line: line.number, commit }
      : { kind: 'file', path, commit: this.git.selectedCommitSha() ?? undefined };
    // The same place again, as after a switch of the mode, is no new choice.
  }, { equal: (a, b) => JSON.stringify(a) === JSON.stringify(b) });
  readonly questions = computed(() => this.cardFocus.questionsOf(this.task(), this.path() ?? ''));

  constructor() {
    const reread = (): void => {
      const location = locationOf(this.task());
      this._location.set(location);
      this.chosen.set(chosenInHistory(location.path));
    };
    window.addEventListener('popstate', reread);
    window.addEventListener('hashchange', reread);
    inject(DestroyRef).onDestroy(() => {
      window.removeEventListener('popstate', reread);
      window.removeEventListener('hashchange', reread);
      this.cardFocus.set(null);
    });

    // The commit and the file of the address open once their lists are there.
    effect(() => {
      const { commit } = this.location();
      this.git.commitChain();
      this.git.change();
      untracked(() => commit ? this.git.selectChainCommit(commit) : this.git.selectAllCommits());
    });
    effect(() => {
      const { path } = this.location();
      this.files();
      if (path) untracked(() => this.git.openFile(path));
    });
    effect(() => {
      const path = this.path();
      const state = this.git.diffState();
      if (path && this.mode() !== 'changes' && state !== 'idle') {
        untracked(() => { if (this.git.fileContent() === null && !this.git.fileError()) this.git.loadFile(path); });
      }
    });
    // A line outside the changed parts is in the whole file.
    effect(() => {
      const { line, path } = this.location();
      if (!line || this.mode() !== 'changes' || this.git.diffState() !== 'loaded' || path !== this.path()) return;
      if (line.side === 'new' && rowIndexOf(this.rows(), line) < 0 && this.modes().some(mode => mode.value === 'whole')) {
        untracked(() => this.update({ mode: 'whole' }));
      }
    });
    // Escape first takes back what was done here; the next one closes the card.
    const modalStack = inject(ModalStackService);
    const undo = computed(() => this.maximized() ? 'maximized' : this.query() ? 'query' : this.location().line ? 'line' : null);
    effect(onCleanup => {
      const what = undo();
      if (!what) return;
      onCleanup(modalStack.push('code-browser', () => {
        if (what === 'maximized') this.maximized.set(false);
        else if (what === 'query') this.query.set('');
        else this.selectLine(null);
      }));
    });
    effect(() => {
      const { line } = this.location();
      const path = this.path();
      this.cardFocus.set(line && path && this.view() === 'files' ? {
        kind: 'line', task: this.task(), tab: 'code', path, line: codeLineToken(line), commit: this.sourceCommit(),
      } : null);
    });
    effect(() => {
      const selection = this.chatSelection();
      untracked(() => this.chatFocus.select(selection));
    });
  }

  /**
   * Read the key from the input of the browser. A copy made by an effect would
   * come late: the address of the card that was left would act on the next card.
   */
  follow(task: () => string): void {
    this.taskSource.set(task);
  }

  show(view: TaskCodeLocation['view']): void {
    this.update(view === 'files' ? { ...EMPTY_CODE_LOCATION, path: this.path() } : { ...EMPTY_CODE_LOCATION, view });
  }

  /** Shows the files of one part, or of every part, and opens the one with the most added lines. */
  openPart(part: string | null): void {
    this.resetFilters();
    const chosen = part ? null : this.chosen();
    this.update({ ...EMPTY_CODE_LOCATION, part }, chosen);
    this.update({ path: part ? firstFileToOpen(this.listedFiles()) : this.path() }, chosen);
  }

  /** Opens a file of the card, at a line of its newest version when one is given. */
  openAt(path: string, line: number | null = null): void {
    this.resetFilters();
    this.update({ ...EMPTY_CODE_LOCATION, path, line: line === null ? null : { side: 'new', number: line } }, path);
  }

  private resetFilters(): void {
    this.query.set('');
    this.area.set(null);
  }

  open(path: string): void {
    if (path === this.path() && path === this.location().path) {
      this.update({}, path);
      // The chat may ask about the whole card by now; this click names the file again.
      this.chatFocus.select(this.chatSelection());
      return;
    }
    const { mode } = this.location();
    this.update({ path, line: null, mode: mode === 'preview' ? 'changes' : mode }, path);
  }

  step(by: 1 | -1): void {
    const path = this.walk()[this.position().index + by];
    if (path) this.open(path);
  }

  showMode(mode: CodeMode): void {
    const { line } = this.location();
    this.update({ path: this.path(), mode, line: mode === 'whole' && line?.side === 'old' ? null : line });
  }

  selectLine(line: CodeLineRef | null): void {
    this.update({ path: this.path(), line }, line ? this.path() : this.chosen());
    // The chat may ask about the whole card by now; a line names its place again.
    if (line) this.chatFocus.select(this.chatSelection());
  }

  showCommit(commit: string | null): void {
    this.update({ ...EMPTY_CODE_LOCATION, commit }, null);
  }

  ask(): void {
    this.chatFocus.select(this.chatSelection());
    this.cardFocus.ask();
  }

  /** Writes the place to the address. `chosen` is the file the person chose; without it, that stays as it is. */
  private update(change: Partial<TaskCodeLocation>, chosen: string | null = untracked(this.chosen)): void {
    const next = { ...untracked(this._location), ...change };
    this._location.set(next);
    this.chosen.set(chosen);
    const hash = withTaskCodeLocation(window.location.hash, next);
    if (hash === null) return;
    const openedFile = next.path === chosen ? null : next.path;
    window.history.replaceState({ ...window.history.state, [OPENED_FILE]: openedFile }, '',
      window.location.pathname + window.location.search + hash);
  }
}

function locationOf(task: string): TaskCodeLocation {
  const hash = window.location.hash;
  return task && codeTailOfTask(routeSegmentOf(hash) ?? '', task) ? readTaskCodeLocation(hash) : EMPTY_CODE_LOCATION;
}

/** The file of the address, or null when the history entry says that the tab opened it by itself. */
function chosenInHistory(path: string | null): string | null {
  return path && window.history.state?.[OPENED_FILE] === path ? null : path;
}

function sentence(text: string | null): string | null {
  const trimmed = text?.trim();
  return !trimmed ? null : /[.!?]$/.test(trimmed) ? trimmed : `${trimmed}.`;
}
