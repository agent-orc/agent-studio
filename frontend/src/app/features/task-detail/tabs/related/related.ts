import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, signal, viewChild } from '@angular/core';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import type { CardConnection, CardConnections } from '../../../../models/card-connections.model';
import { TaskService } from '../../../../services/task.service';
import type { TaskDetailComponent } from '../../task-detail';
import { CommandDeckComponent } from '../../components/command-deck/command-deck.component';
import { isCompleteReferences } from '../../components/references-section/references-completeness';
import { RelationsPaneComponent } from '../../components/relations-pane/relations-pane.component';
import { SkillReceiptsPanelComponent } from '../../components/skill-receipts-panel/skill-receipts-panel.component';
import { BelongsToComponent } from './belongs-to/belongs-to';
import { ConnectionMapComponent } from './connection-map/connection-map';
import { linkedBy } from './related-view.model';
import { SameFilesComponent } from './same-files/same-files';
import { TechnicalDetailsComponent } from './technical-details/technical-details';

/** The cards around one card, what it belongs to and its technical details (AGT-5868). */
@Component({
  selector: 'app-task-related-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [LoadingSurfaceComponent, ConnectionMapComponent, SameFilesComponent, BelongsToComponent, TechnicalDetailsComponent,
    CommandDeckComponent, RelationsPaneComponent, SkillReceiptsPanelComponent],
  templateUrl: './related.html',
  styleUrl: './related.scss',
})
export class TaskRelatedTabComponent {
  private readonly tasks = inject(TaskService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  readonly card = input.required<TaskDetailComponent>();
  readonly deck = viewChild.required(CommandDeckComponent);

  protected readonly info = computed(() => this.card().detail().info);
  protected readonly self = computed<CardConnection>(() => {
    const { key, id, title, state } = this.info();
    return { key: key ?? id, title, lane: state };
  });
  protected readonly next = computed(() => ({ model: this.card().modelDraft(), cliType: this.card().cliTypeDraft(),
    thinkingLevel: this.card().thinkingLevelDraft() }));

  protected readonly read = signal<CardConnections | null>(null);
  protected readonly failed = signal(false);
  protected readonly linkedBy = computed(() => {
    const own = this.info().references;
    return linkedBy(this.read(), new Set([...(own?.relatedTo ?? []), ...(own?.raisedFollowUps ?? [])].map(key => key.toUpperCase())));
  });
  private readonly reloads = signal(0);
  /** What changes the connections of a card: its relations, its lane, its commit and its integration. */
  private readonly source = computed(() => {
    const info = this.info();
    return { id: info.id, project: info.projectName, moved: [info.state, info.commit?.sha, info.integration?.status,
      isCompleteReferences(info.references) ? JSON.stringify(info.references) : ''].join('|') };
  }, { equal: (a, b) => a.id === b.id && a.project === b.project && a.moved === b.moved });

  constructor() {
    let shownId: string | null = null;
    effect(onCleanup => {
      const { id, project } = this.source();
      this.reloads();
      // A refresh of the same card keeps its panels until the reply.
      if (shownId !== id) this.read.set(null);
      shownId = id;
      this.failed.set(false);
      const request = this.tasks.getCardConnections(id, project).subscribe({
        next: data => {
          // A reply without connections must not take the rest of the tab down with it.
          if (data?.sameFiles) this.read.set(data);
          else this.failed.set(true);
        },
        error: () => this.failed.set(true),
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected reload(): void { this.reloads.update(count => count + 1); }

  protected relationChanged(): void {
    this.reload();
    this.card().fileSaved.emit();
  }

  /** The list of every relation stands below the drawing. */
  protected openList(): void {
    const list = this.host.nativeElement.querySelector<HTMLElement>('[data-testid="relations-pane"]');
    list?.scrollIntoView({ block: 'start' });
    list?.focus({ preventScroll: true });
  }
}
