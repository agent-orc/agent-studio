import { ChangeDetectionStrategy, Component, computed, input, output, signal, viewChild } from '@angular/core';
import { StudioIconComponent } from '@studio/ui/components/studio-icon/studio-icon.component';
import { MobileSheetComponent } from '../../../../components/mobile-sheet/mobile-sheet';
import type { ProjectRailGroupView, ProjectRailItem } from '../project-shell/project-shell.config';

/**
 * Project navigation below 768 px (AGT-5489): one button with the name of the
 * current page. It opens a sheet with the groups and pages of the desktop rail.
 */
@Component({
  selector: 'app-project-phone-nav',
  imports: [MobileSheetComponent, StudioIconComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './project-phone-nav.component.html',
  styleUrl: './project-phone-nav.component.scss',
})
export class ProjectPhoneNavComponent {
  readonly projectName = input.required<string>();
  readonly groups = input.required<readonly ProjectRailGroupView[]>();
  /** The page that is open now. */
  readonly current = input.required<ProjectRailItem>();
  readonly pageSelect = output<ProjectRailItem>();
  readonly openFeed = output<void>();

  protected readonly open = signal(false);
  protected readonly sheet = viewChild.required(MobileSheetComponent);

  /** The desktop tree with every parent expanded: a page is followed by its sub-pages. */
  protected readonly sections = computed(() => this.groups().map(group => ({
    id: group.id,
    label: group.label,
    pages: group.nodes.flatMap(node => [
      { item: node.item, nested: false },
      ...node.children.map(item => ({ item, nested: true })),
    ]),
  })));

  /** Safari on phones does not focus a tapped button; the sheet returns the focus to the element that has it now. */
  protected openMenu(opener: HTMLElement): void {
    opener.focus();
    this.open.set(true);
  }

  protected choose(item: ProjectRailItem): void {
    this.sheet().closeThen(() => this.pageSelect.emit(item));
  }

  protected showFeed(): void {
    this.sheet().closeThen(() => this.openFeed.emit());
  }
}
