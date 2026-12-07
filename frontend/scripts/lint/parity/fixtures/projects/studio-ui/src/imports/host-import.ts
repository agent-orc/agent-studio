// studio-ui cannot depend on the Studio host or the chat package.
import { TaskService } from '../../../../src/app/services/task.service';
import { ChatPanel } from 'coding-agent-chat';
import { ChatModel } from 'coding-agent-chat/models';
// Feature deep paths use the studio-ui pattern list instead of the feature one.
import { BoardColumnComponent } from '../../../../src/features/board/components/board-column/board-column.component';
import { formatDate } from '@angular/common';
export const parts = [TaskService, ChatPanel, ChatModel, BoardColumnComponent, formatDate];
