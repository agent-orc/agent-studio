import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { ProtocolPaneComponent } from './protocol-pane.component';
import { ClaudeSessionPollService } from '../../../../polling/services/claude-session-poll.service';
import { CliOutputPollService } from '../../../../polling/services/cli-output-poll.service';
import { SessionEventsPollService } from '../../../../polling/services/session-events-poll.service';
import { RunTimelinePollService } from '../../../../polling/services/run-timeline-poll.service';
import { TaskPipelinePollService } from '../../../../polling/services/task-pipeline-poll.service';
import { ScreenshotsPollService } from '../../../../polling/services/screenshots-poll.service';
import { PlanPollService } from '../../../../polling/services/plan-poll.service';
import { LayoutPanesService } from '../../../services/layout-panes.service';
import { deriveComposeMode, outcomeIssueExplanation } from './protocol-pane-view-model';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('ProtocolPaneComponent (smoke)', () => {
  it('exposes only the simple Activity composer inputs and send output', () => {
    type RemovedControlApi =
      | 'continueMode'
      | 'continueModeChange'
      | 'modeOptions'
      | 'cliType'
      | 'model'
      | 'thinkingLevel'
      | 'availableModels'
      | 'stopJob'
      | 'agentConfigCommit'
      | 'permissionOptions'
      | 'permissionMode'
      | 'onPermissionModeChange'
      | 'chatContextUsage'
      | 'contextBusy'
      | 'onContextRefresh';
    type RemovedControlsAbsent =
      Extract<keyof ProtocolPaneComponent, RemovedControlApi> extends never ? true : false;
    type SimpleChatApiPresent =
      Exclude<
        'followupPrompt' | 'canSendChat' | 'chatSendLabel' | 'followupPromptChange' | 'sendChat',
        keyof ProtocolPaneComponent
      > extends never ? true : false;

    const removedControlsAbsent: RemovedControlsAbsent = true;
    const simpleChatApiPresent: SimpleChatApiPresent = true;
    expect(removedControlsAbsent).toBe(true);
    expect(simpleChatApiPresent).toBe(true);
  });

  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [ProtocolPaneComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        LayoutPanesService,
        ClaudeSessionPollService,
        CliOutputPollService,
        SessionEventsPollService,
        RunTimelinePollService,
        TaskPipelinePollService,
        ScreenshotsPollService,
        PlanPollService,
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ProtocolPaneComponent);
    fixture.componentRef.setInput('detail', {
      info: { id: 'task-1', taskKey: 'demo::task-1', title: 'Demo task', state: '2-ready', watchPath: '/workspace', projectName: 'demo' },
      promptMarkdown: 'Build the demo.', promptHistory: [], titleHistory: [], statusMarkdown: null,
      contextUsage: null, log: [], summaryState: null, reviewEvidence: [],
    });
    fixture.componentRef.setInput('activeInspectorTab', 'activity');
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });
});

describe('deriveComposeMode', () => {
  it('defaults an undefined mode to coding and marks it unguarded', () => {
    expect(deriveComposeMode(undefined)).toEqual({
      mode: 'coding',
      icon: 'code',
      label: 'Coding',
      guarded: false,
    });
  });

  it('marks concept and planning as guarded, matching ContinueModeGuardPolicy', () => {
    expect(deriveComposeMode('concept')).toMatchObject({ icon: 'file-text', label: 'Concept', guarded: true });
    expect(deriveComposeMode('planning')).toMatchObject({ icon: 'clipboard-list', label: 'Planning', guarded: true });
  });

  it('leaves coding and research unguarded', () => {
    expect(deriveComposeMode('coding')).toMatchObject({ guarded: false });
    expect(deriveComposeMode('research')).toMatchObject({ icon: 'search', label: 'Research', guarded: false });
  });
});

describe('outcomeIssueExplanation', () => {
  it('explains an unpushed task branch as a portability warning', () => {
    const text = outcomeIssueExplanation({
      kind: 'task-branch-unpushed',
      label: 'Task branch unpushed',
      severity: 'Warn',
      summary: 'Push status: failed.',
      lastSeenAt: null,
    });

    expect(text).toContain('could not push the task branch to origin after retry');
    expect(text).toContain('not durable for another machine');
  });
});
