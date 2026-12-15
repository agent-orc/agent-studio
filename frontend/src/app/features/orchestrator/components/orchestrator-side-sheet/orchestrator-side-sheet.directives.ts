import type { WatchPathEntry } from '../../../../models/task.model';
import type { TaskService } from '../../../../services/task.service';
import type { OrchestratorChatActivityService } from '../../state/orchestrator-chat-activity.service';
import { orchestratorContextErrorMessage } from './orchestrator-context-key.util';
import { handleBugDirective } from './orchestrator-side-sheet.bug-directive';
import type { OrchestratorThreadTimeline } from './orchestrator-thread-timeline';

/** Dispatches composer commands that have a Studio action and need no model turn. */
export function handleComposerDirective(text: string, project: string, contextKey: string,
  watchPaths: readonly WatchPathEntry[], jobService: TaskService, timeline: OrchestratorThreadTimeline,
  bugTargets: Map<string, { jobId: string; watchPath: string }>, activity: OrchestratorChatActivityService,
  onRightsProposal: (error?: string) => void): void {
  if (/^\/bug(?:\s|$)/.test(text)) {
    handleBugDirective({
      text, project, contextKey, watchPaths, jobService,
      appendUser: (id, ts, body) => timeline.updateTurns(contextKey, current => [
        ...current, { id, ts, role: 'user', text: body },
      ]),
      appendEvent: event => timeline.appendEvent(contextKey, event),
      addTarget: (eventId, jobId, watchPath) => bugTargets.set(eventId, { jobId, watchPath }),
    });
    return;
  }

  activity.start(contextKey);
  jobService.runChatDirectiveAction(contextKey, { kind: 'team.edit', args: { command: text } }).subscribe({
    next: () => {
      activity.finish(contextKey);
      onRightsProposal();
    },
    error: error => {
      activity.finish(contextKey);
      onRightsProposal(orchestratorContextErrorMessage(error, 'Could not propose the team rights change.'));
    },
  });
}
