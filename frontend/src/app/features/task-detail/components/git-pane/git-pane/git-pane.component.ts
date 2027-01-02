import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { GitPaneService } from '../../../services/git-pane.service';
import { LayoutPanesService } from '../../../services/layout-panes.service';
import type { TaskLandedLadder } from '../../../../git';
import type { CodeReviewListEntry } from '../../../../../services/task.service';
import {
  codeReviewVerdictLabel,
  codeReviewVerdictTone,
  type CodeReviewVerdictTone,
} from '../../code-review-verdict.util';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { TaskCommitRoundsComponent } from '../task-commit-rounds/task-commit-rounds.component';
import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';

/** Code review verdict tone to shared status tone (AGT-3403); unknown verdicts are neutral. */
const CODE_REVIEW_STATUS_TONES: Readonly<Record<CodeReviewVerdictTone, StatusTone>> = {
  pass: 'success',
  concerns: 'warning',
  block: 'danger',
  unknown: 'neutral',
};

/**
 * The delivery gates of a card: where its commits are (task branch, develop,
 * main), its delivery rounds, and the review of the shown commit. State and
 * requests live in `GitPaneService`. The files are in the Code tab.
 */
@Component({
  selector: 'app-git-pane',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DatePipe, TaskCommitRoundsComponent, TooltipDirective, StatusIndicatorComponent],
  templateUrl: './git-pane.component.html',
  styleUrls: ['./git-pane.component.scss']
})
export class GitPaneComponent {
  readonly isActiveJob = input<boolean>(false);

  readonly git = inject(GitPaneService);
  private readonly layout = inject(LayoutPanesService);
  /** The message of the shown commit is folded away. Kept in the browser. */
  readonly commitHeaderCollapsed = signal<boolean>(readCommitHeaderCollapsed());

  toggleCommitHeaderCollapsed(): void {
    const next = !this.commitHeaderCollapsed();
    this.commitHeaderCollapsed.set(next);
    writeCommitHeaderCollapsed(next);
  }

  /** The ladder, the rounds and the shown commit are folded into one line. Kept in the browser. */
  readonly headCollapsed = signal<boolean>(readHeadCollapsed());

  toggleHeadCollapsed(): void {
    const next = !this.headCollapsed();
    this.headCollapsed.set(next);
    writeHeadCollapsed(next);
  }

  /** Compact label for the collapsed head strip. */
  readonly headTitle = computed<string>(() => {
    const n = currentCommitCount(this.git.commitChain());
    return n > 1 ? `${n} task commits` : 'Commit details';
  });

  /**
   * Title rendered in the pane header. Surfaces the multi-commit case
   * ("3 task commits") so the user sees at a glance that the chain has
   * more than one entry.
   */
  readonly paneTitle = computed<string>(() => {
    if (this.git.viewMode() === 'commit') {
      const n = currentCommitCount(this.git.commitChain());
      if (n > 1) return `⏺ ${n} task commits`;
      return '⏺ Task commit';
    }
    return 'Delivery gates';
  });

  selectCommitFromHistory(sha: string | null): void {
    if (sha === null) this.git.selectAllCommits();
    else this.git.selectChainCommit(sha);
  }

  selectedCommitSummary(): string {
    const shown = this.git.shownCommit();
    if (shown) return `${shown.shortSha} · ${shown.message.split('\n')[0]}`;
    const files = this.git.commitFiles().length;
    return `All ${currentCommitCount(this.git.commitChain())} commits · ${files} ${files === 1 ? 'file' : 'files'}`;
  }

  // --- Commit-provenance / landed-ladder (ASS-1724) ---------------------
  // The landed ladder (task/<id> -> develop -> main) is derived live off the
  // git graph by the backend and read through git.provenance(). It is the
  // single place the task's develop-merged / main-pending state is shown
  // (UI-feedback 2026-07-09: the redundant "Merged to develop" pill and the
  // per-commit "on develop" membership chips were removed). Each rung carries
  // its own reached/pending tooltip inline in the template.

  /** Short-SHA display; em-dash placeholder when a rung has no resolved HEAD. */
  short(sha: string | null | undefined): string {
    if (!sha) return '—';
    return sha.length > 7 ? sha.slice(0, 7) : sha;
  }

  /**
   * Reached/pending tooltip for the develop-integration ladder rung. Kept as
   * a component method (rather than an inline template ternary) so the rung's
   * conditional stays within the angular-eslint template conditional-complexity
   * budget; the string is identical to the former inline expression.
   */
  integrationRungTooltip(ladder: TaskLandedLadder): string {
    const head = this.short(ladder.integrationHead);
    return ladder.mergedToIntegration
      ? `Merged into ${ladder.integrationBranch} (HEAD now ${head})`
      : `Not yet merged into ${ladder.integrationBranch} (HEAD now ${head})`;
  }

  /** Reached/pending tooltip for the release ladder rung. See {@link integrationRungTooltip}. */
  releaseRungTooltip(ladder: TaskLandedLadder): string {
    const head = this.short(ladder.releaseHead);
    return ladder.releasedToRelease
      ? `Released into ${ladder.releaseBranch} (HEAD now ${head})`
      : `Not yet released into ${ladder.releaseBranch} (HEAD now ${head})`;
  }

  // --- Commit-row code-review rating badge (AGT-1995) --------------------
  // A compact indicator of the code-review verdict for the commit currently
  // shown on the commit line. Tone/label/glyph come from the shared verdict
  // util so this stays in lockstep with the Code Review tab; the review data
  // itself lives on GitPaneService.commitReview().

  reviewTone(verdict: string | null | undefined): CodeReviewVerdictTone {
    return codeReviewVerdictTone(verdict);
  }

  reviewLabel(verdict: string | null | undefined): string {
    return codeReviewVerdictLabel(verdict);
  }

  reviewStatusTone(verdict: string | null | undefined): StatusTone {
    return CODE_REVIEW_STATUS_TONES[codeReviewVerdictTone(verdict)] ?? 'neutral';
  }

  /** Landed-ladder rung: reached is success, pending is neutral (not a finding). */
  ladderTone(reached: boolean): StatusTone {
    return reached ? 'success' : 'neutral';
  }

  /** Tooltip for the rating badge: verdict + one-line summary + affordance. */
  reviewTooltip(review: CodeReviewListEntry): string {
    const label = codeReviewVerdictLabel(review.verdict);
    const summary = (review.summary ?? '').trim();
    const head = summary ? `Code review: ${label} · ${summary}` : `Code review: ${label}`;
    return `${head}. Click to open the Code Review tab.`;
  }

  /**
   * Reveal the prompt pane (if hidden) and focus its Code Review tab. Routed
   * through the shared layout service rather than an @Output so the git pane
   * does not need the task-detail shell to mediate a same-feature navigation.
   */
  openCodeReview(): void {
    this.layout.openPromptTab('code-review');
  }
}

function currentCommitCount(
  commits: readonly { supersededBySha?: string | null; supersededByAttempt?: string | null }[],
): number {
  return commits.filter((commit) =>
    !commit.supersededBySha?.trim() && !commit.supersededByAttempt?.trim()).length;
}

const COMMIT_HEADER_COLLAPSED_KEY = 'taskboard.gitPane.commitHeaderCollapsed';
const HEAD_COLLAPSED_KEY = 'taskboard.gitPane.headCollapsed';

function readCommitHeaderCollapsed(): boolean {
  try { return localStorage.getItem(COMMIT_HEADER_COLLAPSED_KEY) === '1'; }
  catch { return false; }
}

function writeCommitHeaderCollapsed(value: boolean): void {
  try { localStorage.setItem(COMMIT_HEADER_COLLAPSED_KEY, value ? '1' : '0'); }
  catch { /* ignore quota / privacy-mode errors */ }
}

function readHeadCollapsed(): boolean {
  try { return localStorage.getItem(HEAD_COLLAPSED_KEY) === '1'; }
  catch { return false; }
}

function writeHeadCollapsed(value: boolean): void {
  try { localStorage.setItem(HEAD_COLLAPSED_KEY, value ? '1' : '0'); }
  catch { /* ignore quota / privacy-mode errors */ }
}
