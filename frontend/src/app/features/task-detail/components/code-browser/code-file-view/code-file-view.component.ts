import { ChangeDetectionStrategy, Component, computed, inject, model } from '@angular/core';
import { DomSanitizer } from '@angular/platform-browser';
import { MarkdownViewComponent } from 'coding-agent-chat/markdown';
import { TooltipDirective } from 'coding-agent-chat/shared';
import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { SegmentedControlComponent } from '@studio/ui/components/segmented-control/segmented-control.component';
import { DisclosureMarkerComponent } from '@studio/ui/components/disclosure-marker/disclosure-marker.component';
import { GitPaneService } from '../../../services/git-pane.service';
import { detectLanguage } from '../../protocol-pane/run-git-viewer/diff-utils';
import { CodeBrowserState } from '../code-browser.state';
import { CodeFactsService } from '../code-facts.service';
import { baseName, fileMark, folderOf, previewKindOf } from '../code-files.model';
import { CodeLinesComponent } from '../code-lines/code-lines.component';

/** The open file: its name and facts, and its changes, its whole text or its preview. */
@Component({
  selector: 'app-code-file-view',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MarkdownViewComponent, TooltipDirective, AppTooltipDirective, SegmentedControlComponent, DisclosureMarkerComponent, CodeLinesComponent],
  templateUrl: './code-file-view.component.html',
  styleUrl: './code-file-view.component.scss',
})
export class CodeFileViewComponent {
  readonly listOpen = model.required<boolean>();

  readonly state = inject(CodeBrowserState);
  readonly facts = inject(CodeFactsService);
  private readonly git = inject(GitPaneService);
  private readonly sanitizer = inject(DomSanitizer);

  readonly name = computed(() => baseName(this.state.path() ?? ''));
  readonly folder = computed(() => folderOf(this.state.path() ?? ''));
  readonly mark = computed(() => {
    const file = this.state.file();
    const mark = file && fileMark(file);
    return mark === 'moved' && file?.oldPath ? `moved from ${file.oldPath}` : mark;
  });
  readonly lines = computed(() => {
    const file = this.state.file();
    if (!file) return null;
    return `+${file.added.toLocaleString('en-US')} −${file.removed.toLocaleString('en-US')} lines`;
  });
  readonly position = computed(() => {
    const { index, count } = this.state.position();
    return `${index + 1} of ${count}`;
  });
  readonly language = computed(() => detectLanguage(this.state.path()));
  /** A new list of rows belongs to another place, even when the rows look the same. */
  readonly place = computed(() => [this.state.path(), this.state.mode(), this.git.selectedCommitSha()].join('\u0000'));

  readonly markdown = computed(() => previewKindOf(this.state.path()) === 'markdown' ? this.git.fileContent() : null);
  /** Scripts of a page may run, but without the same origin they reach no Studio state and no API. */
  readonly page = computed(() => {
    const content = this.git.fileContent();
    return previewKindOf(this.state.path()) === 'html' && content !== null
      ? this.sanitizer.bypassSecurityTrustHtml(content) : null;
  });

  retry(): void {
    const path = this.state.path();
    if (this.state.mode() === 'changes') this.git.retryDiff();
    else if (path) this.git.loadFile(path);
  }
}
