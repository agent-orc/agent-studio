import { ChangeDetectionStrategy, Component, computed, effect, inject, untracked } from '@angular/core';
import type { TaskCommitRecord } from '../../../../git';
import { GitPaneService } from '../../../services/git-pane.service';
import { CodeBrowserState } from '../code-browser.state';

const WHEN = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });

const KIND_LABELS: Readonly<Record<NonNullable<TaskCommitRecord['kind']>, string>> = {
  built: 'Built by the agent', joined: 'Joined with develop', repaired: 'Repaired',
};

interface CommitRow {
  readonly sha: string;
  readonly short: string;
  readonly what: string;
  readonly subject: string;
  readonly when: string;
  readonly files: number | null;
  readonly lines: string | null;
}

/** The commits of a card, the newest first. A commit opens its files. */
@Component({
  selector: 'app-code-commits',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './code-commits.component.html',
  styleUrl: './code-commits.component.scss',
})
export class CodeCommitsComponent {
  readonly git = inject(GitPaneService);
  readonly state = inject(CodeBrowserState);

  /** The commits of the card, and the repair commit that brought them to the branch. */
  readonly rows = computed<CommitRow[]>(() => {
    const records = this.git.commitRecords();
    const own = [...this.git.activeCommitChain()].reverse().map((commit): CommitRow => {
      const record = records.find(entry => entry.sha === commit.sha);
      return record ? rowOf(record) : {
        sha: commit.sha, short: commit.shortSha, what: this.git.commitRecordsState() === 'loaded' ? KIND_LABELS.built : '–',
        subject: commit.message.split('\n', 1)[0], when: WHEN.format(new Date(commit.at)), files: commit.filesChanged, lines: null,
      };
    });
    const repairs = records.filter(record => record.kind === 'repaired' && !own.some(row => row.sha === record.sha));
    return [...repairs.map(rowOf), ...own];
  });
  readonly failed = computed(() => this.git.commitRecordsState() === 'error');

  constructor() {
    effect(() => {
      this.git.commitChain();
      this.git.commitRecordsState();
      untracked(() => { if (!this.failed()) this.git.loadCommitRecords(); });
    });
  }
}

function rowOf(record: TaskCommitRecord): CommitRow {
  const number = (value: number): string => value.toLocaleString('en-US');
  return {
    sha: record.sha, short: record.shortSha, what: KIND_LABELS[record.kind ?? 'built'], subject: record.subject,
    when: WHEN.format(new Date(record.authorDateUtc)), files: record.filesChanged,
    lines: `+${number(record.added)} −${number(record.removed)}`,
  };
}
