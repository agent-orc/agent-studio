import { Directive, computed, inject, input } from '@angular/core';
import type { TaskInfo } from '../../../models/task.model';
import { BoardDocumentFocusDirective } from './board-document-focus';

@Directive({
  selector: '[appBoardDocumentCard]',
  host: {
    '[attr.data-document-highlight]': 'highlight()',
    '(click)': 'onCardBodyClick($event)',
  },
})
export class BoardDocumentCardDirective {
  readonly task = input.required<TaskInfo>({ alias: 'appBoardDocumentCard' });
  private readonly board = inject(BoardDocumentFocusDirective, { optional: true });
  readonly highlight = computed(() => {
    const active = this.board?.active();
    if (!active) return null;
    const { projectName, dossier } = this.task();
    return this.board?.documentKey(projectName, dossier?.path) === active.key ? 'match' : 'dimmed';
  });

  onCardBodyClick(event: MouseEvent): void {
    const { projectName, dossier } = this.task();
    if (!this.board || !dossier?.path
      || (event.target as Element | null)?.closest('button, a, input, select, textarea, [role="button"]')) return;
    this.board.toggle(projectName, dossier);
    event.stopPropagation();
  }
}
