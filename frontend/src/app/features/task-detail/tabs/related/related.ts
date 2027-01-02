import { ChangeDetectionStrategy, Component, input, viewChild } from '@angular/core';
import type { TaskDetailComponent } from '../../task-detail';
import { CommandDeckComponent } from '../../components/command-deck/command-deck.component';
import { RelationsPaneComponent } from '../../components/relations-pane/relations-pane.component';
import { SkillReceiptsPanelComponent } from '../../components/skill-receipts-panel/skill-receipts-panel.component';

@Component({
  selector: 'app-task-related-tab',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [CommandDeckComponent, RelationsPaneComponent, SkillReceiptsPanelComponent],
  templateUrl: './related.html',
  styleUrl: './related.scss',
})
export class TaskRelatedTabComponent {
  readonly card = input.required<TaskDetailComponent>();
  readonly deck = viewChild.required(CommandDeckComponent);
}
