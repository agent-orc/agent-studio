import { ChangeDetectionStrategy, Component, ElementRef, computed, input, model, output, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { SegmentedControlComponent, type SegmentedOption } from '@studio/ui/components/segmented-control/segmented-control.component';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { CreateRegistryProjectRequest } from '../../../../models/task.model';
import { findRepository, searchRepositories, type RepositoryChoice, type RepositoryOption } from '../onboard-project-dialog/onboard-project.model';

export type RepositoryTemplate = NonNullable<CreateRegistryProjectRequest['createRepository']>['template'];

/**
 * AGT-5514: the repository of a new project. One field searches the repositories the
 * GitHub App reaches and takes a typed URL; without a connected App it is a plain URL
 * field. A new repository and, on the local profile, an existing folder are the other choices.
 */
@Component({
  selector: 'app-onboard-repository-input',
  standalone: true,
  imports: [FormsModule, SegmentedControlComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './onboard-repository-input.component.html',
  styleUrl: './onboard-repository-input.component.scss',
})
export class OnboardRepositoryInputComponent {
  readonly choices = input.required<readonly SegmentedOption<RepositoryChoice>[]>();
  /** Null without a connected App. */
  readonly repositories = input<readonly RepositoryOption[] | null>(null);
  /** Why the list may miss a repository. */
  readonly problem = input<string | null>(null);
  readonly hint = input('');
  readonly error = input<string | null>(null);
  readonly disabled = input(false);

  readonly choice = model.required<RepositoryChoice>();
  readonly url = model.required<string>();
  readonly folder = model.required<string>();
  readonly owner = model.required<string>();
  readonly name = model.required<string>();
  readonly visibility = model.required<'public' | 'private'>();
  readonly template = model.required<RepositoryTemplate>();
  readonly left = output<void>();

  readonly listOpen = signal(false);
  readonly active = signal(-1);
  readonly matches = computed(() => searchRepositories(this.repositories() ?? [], this.url()));
  readonly selected = computed(() => findRepository(this.repositories() ?? [], this.url()));
  readonly listVisible = computed(() => this.listOpen() && !this.disabled() && this.matches().length > 0);
  private readonly list = viewChild<ElementRef<HTMLElement>>('list');

  type(value: string): void {
    this.url.set(value);
    this.active.set(-1);
    this.listOpen.set(true);
  }

  pick(option: RepositoryOption): void {
    this.url.set(option.cloneUrl);
    this.close();
  }

  close(): void {
    this.listOpen.set(false);
    this.active.set(-1);
  }

  /** A typed name of the list becomes its URL, so the field always shows what is sent. */
  leave(): void {
    const selected = this.selected();
    if (selected) this.url.set(selected.cloneUrl);
    this.close();
    this.left.emit();
  }

  onKey(event: KeyboardEvent): void {
    if (event.key === 'Escape' && this.listVisible()) {
      // The first Escape closes the list, not the dialog.
      event.stopPropagation();
      this.close();
    } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      if (!this.repositories()) return;
      event.preventDefault();
      if (!this.listVisible()) { this.listOpen.set(true); return; }
      const count = this.matches().length;
      this.active.update(index => event.key === 'ArrowDown' ? (index + 1) % count : (index <= 0 ? count : index) - 1);
      this.list()?.nativeElement.children[this.active()]?.scrollIntoView?.({ block: 'nearest' });
    } else if (event.key === 'Enter' && this.listVisible() && this.active() >= 0) {
      event.preventDefault();
      this.pick(this.matches()[this.active()]);
    }
  }
}
