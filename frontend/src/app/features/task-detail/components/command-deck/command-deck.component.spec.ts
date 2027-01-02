import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import type { TaskInfo } from '../../../../models/task.model';
import { CommandDeckComponent } from './command-deck.component';

function job(overrides: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '2-ready', watchPath: '/workspace', projectName: 'demo',
    cliType: 'codex', model: 'gpt-6', ...overrides,
  } as TaskInfo;
}

async function build(overrides: Partial<TaskInfo> = {}, isRunning = false) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [CommandDeckComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
  }).compileComponents();
  const fixture = TestBed.createComponent(CommandDeckComponent);
  fixture.componentRef.setInput('job', job(overrides));
  fixture.componentRef.setInput('watchPaths', [{ path: '/workspace', name: 'demo' }]);
  fixture.componentRef.setInput('modelDraft', 'gpt-6');
  fixture.componentRef.setInput('isRunning', isRunning);
  fixture.detectChanges();
  return fixture;
}

const query = (fixture: Awaited<ReturnType<typeof build>>, testId: string) =>
  fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLElement | null;

afterEach(() => TestBed.resetTestingModule());

describe('CommandDeckComponent (AGT-5021 deck)', () => {
  it('shows its settings immediately in Related', async () => {
    const fixture = await build();
    expect(query(fixture, 'deck-toggle')).toBeNull();
    expect(query(fixture, 'deck-body')).not.toBeNull();
  });

  it('shows project, pin mode, worktree and branch when open', async () => {
    const fixture = await build({
      executionLocation: { state: 'running', executionKind: 'local', worktreePath: '/wt/agt-1', branch: 'task/agt-1' } as unknown as TaskInfo['executionLocation'],
    });
    expect(query(fixture, 'commandbar-project')).not.toBeNull();
    // The model and thinking level are on Cost (AGT-5859).
    expect(query(fixture, 'overview-agent')).toBeNull();
    expect(query(fixture, 'deck-worktree')?.textContent).toBe('/wt/agt-1');
    expect(query(fixture, 'deck-branch')?.textContent).toBe('task/agt-1');
  });

  it('leaves out a worktree and branch the card does not have', async () => {
    const fixture = await build();
    expect(query(fixture, 'deck-worktree')).toBeNull();
    expect(query(fixture, 'deck-branch')).toBeNull();
  });

  it('emits the full log and editor actions', async () => {
    const fixture = await build();
    const seen: string[] = [];
    fixture.componentInstance.openLog.subscribe(() => seen.push('log'));
    fixture.componentInstance.openInVsCode.subscribe(() => seen.push('vscode'));
    query(fixture, 'deck-cli-log')!.click();
    query(fixture, 'open-in-vscode')!.click();
    expect(seen).toEqual(['log', 'vscode']);
  });
});
