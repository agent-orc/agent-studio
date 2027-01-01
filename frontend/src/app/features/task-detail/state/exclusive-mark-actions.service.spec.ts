import { describe, expect, it } from 'vitest';
import {
  EXCLUSIVE_OFF_ACTION,
  EXCLUSIVE_ON_ACTION,
  exclusiveAction,
  exclusiveMenuItems,
  exclusiveMenuRow,
  exclusiveTriageButton,
} from './exclusive-mark-actions.service';
import { TaskState } from '../../../models/task.model';
import type { TaskInfo, TaskMode } from '../../../models/task.model';

const MARK = { reason: 'Migration touches every module', by: 'human:owner', at: '2026-12-13T09:00:00Z' };

function card(state: string, overrides: Partial<TaskInfo> = {}, mode: TaskMode = 'coding'): TaskInfo {
  return { id: 'DEMO-9', state, mode, projectName: 'Demo', exclusive: null, ...overrides } as TaskInfo;
}

describe('AGT-5029 exclusive mark actions', () => {
  it('offers Run alone on an open card that writes files', () => {
    expect(exclusiveAction(card(TaskState.Ready))).toBe('on');
    expect(exclusiveMenuRow(card(TaskState.Backlog), false)).toMatchObject({ id: EXCLUSIVE_ON_ACTION, label: 'Run alone in project' });
  });

  it('offers Allow parallel runs on a marked card in any lane', () => {
    for (const state of [TaskState.Ready, TaskState.Progress, TaskState.Completed]) {
      const row = exclusiveMenuRow(card(state, { exclusive: MARK }), true);
      expect(row).toMatchObject({ id: EXCLUSIVE_OFF_ACTION, label: 'Allow parallel runs', disabled: true });
      expect(row?.tooltip).toContain(MARK.reason);
    }
  });

  it('separates the row from earlier rows only when there are any', () => {
    expect(exclusiveMenuItems(card(TaskState.Ready), false, true).map(item => item.kind)).toEqual(['separator', 'row']);
    expect(exclusiveMenuItems(card(TaskState.Ready), false, false).map(item => item.kind)).toEqual(['row']);
    expect(exclusiveMenuItems(card(TaskState.Archive), false, true)).toEqual([]);
  });

  it('offers nothing on a closed or read-only card without a mark', () => {
    expect(exclusiveAction(card(TaskState.Completed))).toBeNull();
    expect(exclusiveAction(card(TaskState.Archive))).toBeNull();
    expect(exclusiveAction(card(TaskState.Ready, {}, 'research'))).toBeNull();
    expect(exclusiveAction(card(TaskState.Ready, {}, 'planning'))).toBeNull();
  });

  it('maps the two menu rows to exclusive triage intents and ignores other rows', () => {
    expect(exclusiveTriageButton(EXCLUSIVE_ON_ACTION)?.intent).toEqual({ kind: 'exclusive', on: true });
    expect(exclusiveTriageButton(EXCLUSIVE_OFF_ACTION)?.intent).toEqual({ kind: 'exclusive', on: false });
    expect(exclusiveTriageButton('delete')).toBeNull();
  });
});
