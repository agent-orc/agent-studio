import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { DossierSliceLinkComponent } from '../../../../../components/dossier-slice-link/dossier-slice-link';
import type { CardConnection } from '../../../../../models/card-connections.model';
import type { TaskDossier, TaskInfo } from '../../../../../models/task.model';
import { laneName } from '../../../../../models/lane-presentation';
import { TaskGoalLinkComponent } from '../../../components/task-goal-link/task-goal-link.component';
import { cardHref } from '../../delivery/delivery-view.model';

/** "Belongs to": the goal and the concept of the card, and the cards created from it. */
@Component({
  selector: 'app-belongs-to',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [TaskGoalLinkComponent, DossierSliceLinkComponent],
  templateUrl: './belongs-to.html',
  styleUrl: './belongs-to.scss',
})
export class BelongsToComponent {
  readonly info = input.required<TaskInfo>();
  readonly subCards = input.required<CardConnection[]>();
  /** The concept link of the connections read: a card opened by its address has none of its own. */
  readonly dossier = input<TaskDossier | null>(null);

  protected readonly goal = computed(() => this.info().goal?.key?.trim() ? this.info().goal! : null);
  protected readonly concept = computed(() => [this.info().dossier, this.dossier()].find(link => link?.path) ?? null);
  protected readonly cardHref = cardHref;
  protected readonly laneName = laneName;
}
