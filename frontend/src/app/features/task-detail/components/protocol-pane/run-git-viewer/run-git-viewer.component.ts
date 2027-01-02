import {
  ChangeDetectionStrategy,
  Component,
  computed,
  inject,
  input,
  output,
  signal,
  DoCheck,
  OnDestroy,
} from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { Subscription } from 'rxjs';
import type { TaskInfo } from '../../../../../models/task.model';
import type { RunFileChange, RunRecord } from '../../../../../features/run-timeline';
import { OverlayPortalDirective } from '@studio/ui/directives/overlay-portal.directive';
import { RunGitCacheService } from '../../../services/run-git-cache.service';
import { highlightBlock } from '../../beautiful-results/highlight-lazy';
import { perfMark, perfMeasure } from '../../../../../utils/perf-tracker';
import {
  buildTree,
  findFirstLeaf,
  splitDiff,
  detectLanguage,
  detectNewFile,
  type TreeNode,
  type DiffLine,
  type HighlightedLine,
} from './diff-utils';
import { isLargeDiff, describeDiffSize } from '../../../../../utils/large-diff-gate';
import { copyFeedback, type CopyState } from '../../../../../services/copy-feedback.util';
import { IconComponent } from '../../../../../components/icon/icon.component';

interface RunLoadContext {
  jobId: string;
  watchPath: string;
  runIndex: number;
}

@Component({
  selector: 'app-run-git-viewer',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [IconComponent, NgTemplateOutlet, OverlayPortalDirective],
  templateUrl: './run-git-viewer.component.html',
  styleUrl: './run-git-viewer.component.scss',
})
export class RunGitViewerComponent implements DoCheck, OnDestroy {
  readonly job = input<TaskInfo | null>(null);
  readonly run = input<RunRecord | null>(null);
  readonly visible = input<boolean>(false);

  readonly closeRequest = output<void>();

  // --- Per-run overlay state ---
  readonly files = signal<RunFileChange[]>([]);
  readonly filesState = signal<'idle' | 'loading' | 'loaded' | 'error'>('idle');
  readonly filesError = signal<string | null>(null);
  readonly selectedPath = signal<string | null>(null);
  /** Path of the tree node that currently owns keyboard focus (roving tabindex). */
  private readonly activePath = signal<string | null>(null);
  readonly diffText = signal<string>('');
  readonly diffState = signal<'idle' | 'loading' | 'loaded' | 'error'>('idle');
  readonly diffError = signal<string | null>(null);
  readonly expanded = signal<Set<string>>(new Set(['']));
  readonly copyState = signal<CopyState>('idle');

  readonly totalAdded = computed(() => this.files().reduce((s, f) => s + f.added, 0));
  readonly totalRemoved = computed(() => this.files().reduce((s, f) => s + f.removed, 0));
  readonly totalFiles = computed(() => this.files().length);
  readonly rootChildren = computed<TreeNode[]>(() => buildTree(this.files()));

  /** Flattened list of the rows the user can currently see, honouring the
   *  expanded folders. Drives both keyboard navigation and roving tabindex. */
  readonly visibleNodes = computed<{ node: TreeNode; depth: number }[]>(() => {
    const out: { node: TreeNode; depth: number }[] = [];
    const expanded = this.expanded();
    const walk = (nodes: TreeNode[], depth: number): void => {
      for (const n of nodes) {
        out.push({ node: n, depth });
        if (n.isFolder && expanded.has(n.fullPath)) walk(n.children, depth + 1);
      }
    };
    walk(this.rootChildren(), 0);
    return out;
  });

  /** The single node reachable by Tab (roving tabindex): last-focused, else
   *  the selected file, else the first visible node. */
  readonly rovingPath = computed<string | null>(() => {
    const rows = this.visibleNodes();
    if (rows.length === 0) return null;
    const active = this.activePath();
    if (active && rows.some((r) => r.node.fullPath === active)) return active;
    const sel = this.selectedPath();
    if (sel && rows.some((r) => r.node.fullPath === sel)) return sel;
    return rows[0].node.fullPath;
  });
  readonly diffLines = computed<DiffLine[]>(() => splitDiff(this.diffText()));
  readonly highlightedLines = signal<HighlightedLine[] | null>(null);
  readonly isNewFile = computed<boolean>(() => detectNewFile(this.diffText()));

  // Large-file gate (central threshold in utils/large-diff-gate): a huge
  // diff is not rendered automatically - building one DOM node per line
  // plus the per-line syntax-highlight pass is what makes the overlay
  // sluggish. Show a compact placeholder until the operator clicks
  // "Show diff"; reveal is remembered per-path for the session, with a
  // "show all" escape hatch.
  private readonly revealedPaths = signal<Set<string>>(new Set<string>());
  readonly revealAllLarge = signal(false);
  readonly diffIsLarge = computed<boolean>(() => isLargeDiff(this.diffText()));
  readonly diffSizeLabel = computed<string>(() => describeDiffSize(this.diffText()));
  readonly selectedFileStatus = computed<string>(() => {
    const path = this.selectedPath();
    if (!path) return '';
    return this.files().find((f) => f.path === path)?.status ?? '';
  });
  readonly diffGated = computed<boolean>(() => {
    if (!this.diffIsLarge()) return false;
    if (this.revealAllLarge()) return false;
    const path = this.selectedPath();
    return !(path && this.revealedPaths().has(path));
  });

  private readonly runGitCache = inject(RunGitCacheService);
  private readonly highlight = highlightBlock;
  private readonly loadContext = computed<RunLoadContext | null>(() => {
    const job = this.job();
    const run = this.run();
    return this.visible() && job && run
      ? { jobId: job.id, watchPath: job.watchPath, runIndex: run.index }
      : null;
  }, {
    equal: (a, b) => a?.jobId === b?.jobId && a?.watchPath === b?.watchPath && a?.runIndex === b?.runIndex,
  });
  private activeContext: RunLoadContext | null = null;
  private runReads = new Subscription();
  private diffRead: Subscription | null = null;

  ngDoCheck(): void {
    const context = this.loadContext();
    if (context === this.activeContext) return;

    this.runReads.unsubscribe();
    this.runReads = new Subscription();
    this.diffRead = null;
    this.activeContext = context;
    this.files.set([]);
    this.filesState.set(context ? 'loading' : 'idle');
    this.filesError.set(null);
    this.selectedPath.set(null);
    this.activePath.set(null);
    this.diffText.set('');
    this.diffState.set('idle');
    this.diffError.set(null);
    this.highlightedLines.set(null);

    if (context) this.loadFiles(context);
  }

  ngOnDestroy(): void {
    this.activeContext = null;
    this.runReads.unsubscribe();
  }

  private isCurrentRun(context: RunLoadContext): boolean {
    return this.activeContext === context && this.loadContext() === context;
  }

  readonly copyLabel = computed(() => copyFeedback(this.copyState(), { icon: 'clipboard-list', text: 'Copy diff' }));

  copyDiff(): void {
    const text = this.diffText();
    if (!text) return;
    navigator.clipboard?.writeText(text).then(
      () => { this.copyState.set('copied'); setTimeout(() => this.copyState.set('idle'), 2000); },
      () => { this.copyState.set('failed'); setTimeout(() => this.copyState.set('idle'), 2000); },
    );
  }

  short(sha: string | null): string {
    return !sha ? '' : sha.length > 12 ? sha.slice(0, 8) : sha;
  }

  onNodeClick(node: TreeNode): void {
    this.activePath.set(node.fullPath);
    if (node.isFolder) {
      this.setExpanded(node.fullPath, !this.expanded().has(node.fullPath));
      return;
    }
    if (!node.change || this.selectedPath() === node.fullPath) return;
    this.selectedPath.set(node.fullPath);
    this.loadDiff(node.fullPath);
  }

  /**
   * Keyboard navigation for the run diff tree (roving tabindex + ARIA `tree`).
   * Bound on the tree container so it only fires while focus is inside the
   * tree. ↑/↓ move the selection through the visible rows and load the
   * focused file's diff; ←/→ collapse / expand folders.
   */
  onTreeKeydown(event: KeyboardEvent): void {
    const rows = this.visibleNodes();
    if (rows.length === 0) return;
    const tree = event.currentTarget as HTMLElement;
    let index = rows.findIndex((r) => r.node.fullPath === this.rovingPath());
    if (index < 0) index = 0;
    const { node, depth } = rows[index];
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        this.focusNodeAt(Math.min(index + 1, rows.length - 1), tree);
        break;
      case 'ArrowUp':
        event.preventDefault();
        this.focusNodeAt(Math.max(index - 1, 0), tree);
        break;
      case 'ArrowRight':
        event.preventDefault();
        if (node.isFolder) {
          if (!this.expanded().has(node.fullPath)) this.setExpanded(node.fullPath, true);
          else if (node.children.length) this.focusNodeAt(index + 1, tree);
        }
        break;
      case 'ArrowLeft':
        event.preventDefault();
        if (node.isFolder && this.expanded().has(node.fullPath)) {
          this.setExpanded(node.fullPath, false);
        } else {
          for (let i = index - 1; i >= 0; i--) {
            if (rows[i].depth < depth) { this.focusNodeAt(i, tree); break; }
          }
        }
        break;
      case 'Enter':
      case ' ':
        event.preventDefault();
        this.onNodeClick(node);
        break;
      case 'Home':
        event.preventDefault();
        this.focusNodeAt(0, tree);
        break;
      case 'End':
        event.preventDefault();
        this.focusNodeAt(rows.length - 1, tree);
        break;
    }
  }

  private focusNodeAt(index: number, tree: HTMLElement): void {
    const entry = this.visibleNodes()[index];
    if (!entry) return;
    this.activePath.set(entry.node.fullPath);
    // Landing on a file selects it so its diff loads on the right.
    if (!entry.node.isFolder && entry.node.change && this.selectedPath() !== entry.node.fullPath) {
      this.selectedPath.set(entry.node.fullPath);
      this.loadDiff(entry.node.fullPath);
    }
    tree.querySelectorAll<HTMLElement>('.rgv__node')[index]?.focus();
  }

  private setExpanded(path: string, on: boolean): void {
    const next = new Set(this.expanded());
    if (on) next.add(path); else next.delete(path);
    this.expanded.set(next);
  }

  private loadFiles(context: RunLoadContext): void {
    perfMark('run-files-fetch');
    const { jobId, runIndex, watchPath } = context;
    this.runReads.add(this.runGitCache.getFiles(jobId, runIndex, watchPath).subscribe({
      next: (res) => {
        if (!this.isCurrentRun(context)) return;
        this.files.set(res.files ?? []);
        const e = new Set<string>(['']);
        for (const f of res.files ?? []) {
          const segs = f.path.split('/');
          for (let i = 1; i < segs.length; i++) e.add(segs.slice(0, i).join('/'));
          break;
        }
        this.expanded.set(e);
        this.filesState.set('loaded');
        perfMark('run-files-rendered');
        perfMeasure('run-files-fetch-to-rendered', 'run-files-fetch', 'run-files-rendered');
        const leaf = findFirstLeaf(this.rootChildren());
        if (leaf) { this.selectedPath.set(leaf.fullPath); this.loadDiff(leaf.fullPath, context); }
      },
      error: (err) => {
        if (!this.isCurrentRun(context)) return;
        this.filesError.set(err?.error?.error || err?.message || 'Could not load files.');
        this.filesState.set('error');
      },
    }));
  }

  revealCurrentDiff(): void {
    const path = this.selectedPath();
    if (!path) return;
    const next = new Set(this.revealedPaths());
    next.add(path);
    this.revealedPaths.set(next);
    this.highlightCurrentDiff(path);
  }

  revealAll(): void {
    this.revealAllLarge.set(true);
    const path = this.selectedPath();
    if (path) this.highlightCurrentDiff(path);
  }

  private loadDiff(path: string, context = this.activeContext): void {
    if (!context || !this.isCurrentRun(context)) return;
    this.diffRead?.unsubscribe();
    // The selection scope outlives the HTTP read so highlighting can finish.
    const read = new Subscription();
    this.diffRead = read;
    this.runReads.add(read);
    const { jobId, runIndex, watchPath } = context;
    perfMark('run-diff-fetch');
    this.diffState.set('loading');
    this.diffError.set(null);
    this.diffText.set('');
    this.highlightedLines.set(null);
    read.add(this.runGitCache.getDiff(jobId, runIndex, path, watchPath).subscribe({
      next: (res) => {
        if (read.closed || !this.isCurrentRun(context)) return;
        this.diffText.set(res.diff ?? '');
        this.diffState.set('loaded');
        perfMark('run-diff-rendered');
        perfMeasure('run-diff-fetch-to-rendered', 'run-diff-fetch', 'run-diff-rendered');
        // Skip the per-line highlight pass while the diff is gated; it
        // runs once the operator reveals it.
        if (!this.diffGated()) this.highlightCurrentDiff(path);
      },
      error: (err) => {
        if (read.closed || !this.isCurrentRun(context)) return;
        this.diffError.set(err?.error?.error || err?.message || 'Could not load diff.');
        this.diffState.set('error');
      },
    }));
  }

  private async highlightCurrentDiff(forPath: string): Promise<void> {
    const context = this.activeContext;
    const read = this.diffRead;
    if (!context || !read || !this.isCurrentRun(context) || this.diffState() !== 'loaded') return;
    const lang = detectLanguage(forPath);
    if (!lang) { this.highlightedLines.set(null); return; }
    const lines = this.diffLines();
    const tasks = lines.map(async (line) => {
      if (line.kind === 'add' || line.kind === 'del' || line.kind === 'ctx') {
        const { html } = await this.highlight(line.body, lang);
        return { ...line, highlightedHtml: html };
      }
      return { ...line, highlightedHtml: null };
    });
    const highlighted = await Promise.all(tasks);
    if (!read.closed && this.isCurrentRun(context)) this.highlightedLines.set(highlighted);
  }
}
