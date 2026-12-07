// The studio-ui override comes after the spec override, so specs stay restricted.
import { TaskService } from '../../../../src/app/services/task.service';
import { BoardColumnComponent } from '../../../../src/features/board/components/board-column/board-column.component';
export const parts = [TaskService, BoardColumnComponent];
