import { ChangeDetectionStrategy, Component, computed, effect, inject, input, linkedSignal, output } from '@angular/core';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import type { GitFileChange } from '../../../../git';
import { GitPaneService } from '../../../services/git-pane.service';
import { CodeBrowserState } from '../code-browser.state';
import { CodeFactsService } from '../code-facts.service';
import { CodeCommitsComponent } from '../code-commits/code-commits.component';
import { CodeFileTreeComponent } from '../code-file-tree/code-file-tree.component';
import { CodeFileViewComponent } from '../code-file-view/code-file-view.component';
import { CodeStructureComponent } from '../code-structure/code-structure/code-structure.component';
import { CodeStructureService } from '../code-structure/code-structure.service';

/**
 * The Code tab: read and search the files of a card, see the changes or the
 * whole file, see the structure of the change, and select the line a question is about.
 */
@Component({
  selector: 'app-code-browser',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [SegmentedControlComponent, CodeCommitsComponent, CodeFileTreeComponent, CodeFileViewComponent, CodeStructureComponent],
  providers: [CodeBrowserState, CodeFactsService, CodeStructureService],
  templateUrl: './code-browser.component.html',
  styleUrl: './code-browser.component.scss',
})
export class CodeBrowserComponent {
  readonly task = input.required<string>();
  readonly project = input.required<string>();
  readonly phone = input(false);
  /** Only the card the agent works on owns the working files. */
  readonly isActiveJob = input(false);
  readonly openEditor = output<void>();

  readonly git = inject(GitPaneService);
  readonly state = inject(CodeBrowserState);
  private readonly facts = inject(CodeFactsService);

  private readonly structure = inject(CodeStructureService);

  /** On a phone the list starts closed and opens above the code. The files of a part start as a list. */
  readonly listOpen = linkedSignal(() => !this.phone() || this.state.part() !== null);

  readonly views = computed(() => [
    { value: 'files' as const, label: `Files ${this.cardFiles().length.toLocaleString('en-US')}`, testid: 'code-view-files' },
    { value: 'structure' as const, label: 'Structure', testid: 'code-view-structure' },
    { value: 'commits' as const, label: `Commits ${this.git.activeCommitChain().length.toLocaleString('en-US')}`, testid: 'code-view-commits' },
  ]);
  /** The files of the whole card, also while one commit is shown. */
  private readonly cardFiles = computed<readonly GitFileChange[]>(() => this.git.viewMode() === 'commit'
    ? this.git.change()?.files ?? [] : this.isActiveJob() ? this.git.files() : []);
  readonly sums = computed(() => {
    const files = this.cardFiles();
    if (!files.length) return null;
    const sum = (key: 'added' | 'removed'): string =>
      files.reduce((total, file) => total + file[key], 0).toLocaleString('en-US');
    return `+${sum('added')} −${sum('removed')} lines`;
  });
  readonly landedThrough = computed(() => this.git.change()?.landed?.repairKey ?? null);
  readonly landedBranch = computed(() => this.git.change()?.landed?.branch || 'develop');
  readonly shownCommit = computed(() => this.git.selectedCommitSha()?.slice(0, 7) ?? null);

  /** What stands in the place of the files while there are none. */
  readonly notice = computed<{ text: string; retry: boolean } | null>(() => {
    if (this.git.viewMode() === 'commit') {
      switch (this.git.commitFilesState()) {
        case 'error': return { text: 'The files could not be loaded.', retry: true };
        case 'loaded': return this.git.commitFiles().length ? null
          : { text: 'These commits changed no files.', retry: false };
        default: return { text: 'The files are loading.', retry: false };
      }
    }
    if (!this.isActiveJob()) {
      return { text: 'This card has no commit yet. Files that are not in a commit are shown only for the card the agent works on.', retry: false };
    }
    const status = this.git.status();
    if (!status) return { text: this.git.loading() ? 'The files are loading.' : 'The working files could not be read.', retry: !this.git.loading() };
    if (status.error) return { text: status.error, retry: true };
    if (!status.isRepo) return { text: 'The project folder is not a Git repository.', retry: false };
    return status.files.length ? null : { text: 'The agent has changed no files yet.', retry: false };
  });

  constructor() {
    this.state.follow(this.task);
    effect(() => {
      this.facts.project.set(this.project());
      this.facts.path.set(this.state.view() === 'files' ? this.state.path() : null);
    });
    effect(() => {
      // The change names the revision; reading before it is known would read twice.
      const waits = this.git.viewMode() === 'commit' && !this.git.change() && this.git.commitFilesState() !== 'error';
      if (!waits && (this.state.view() === 'structure' || this.state.part())) {
        this.structure.load(this.task(), this.project(), this.git.change()?.headSha ?? null);
      }
    });
  }

  retry(): void {
    if (this.git.viewMode() === 'commit') this.git.retryCommitFiles();
    else this.git.refresh();
  }

  openFile(path: string): void {
    this.state.open(path);
    if (this.phone()) this.listOpen.set(false);
  }
}
