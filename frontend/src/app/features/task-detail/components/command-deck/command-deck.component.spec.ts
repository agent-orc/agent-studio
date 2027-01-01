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

async function build(open: boolean, overrides: Partial<TaskInfo> = {}, isRunning = false) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [CommandDeckComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
  }).compileComponents();
  const fixture = TestBed.createComponent(CommandDeckComponent);
  fixture.componentRef.setInput('job', job(overrides));
  fixture.componentRef.setInput('watchPaths', [{ path: '/workspace', name: 'demo' }]);
  fixture.componentRef.setInput('cliTypeDraft', 'codex');
  fixture.componentRef.setInput('modelDraft', 'gpt-6');
  fixture.componentRef.setInput('thinkingLevelDraft', 'high');
  fixture.componentRef.setInput('isRunning', isRunning);
  fixture.componentRef.setInput('open', open);
  fixture.detectChanges();
  return fixture;
}

const query = (fixture: Awaited<ReturnType<typeof build>>, testId: string) =>
  fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLElement | null;

afterEach(() => TestBed.resetTestingModule());

describe('CommandDeckComponent (AGT-5021 deck)', () => {
  it('starts closed with the agent in one line and the disclosure marker first', async () => {
    const fixture = await build(false);
    const toggle = query(fixture, 'deck-toggle')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(toggle.firstElementChild?.tagName.toLowerCase()).toBe('app-disclosure-marker');
    expect(query(fixture, 'deck-summary')?.textContent).toContain('gpt-6 · high');
    expect(query(fixture, 'deck-body')).toBeNull();
  });

  it('shows project, agent, pin mode, worktree and branch when open', async () => {
    const fixture = await build(true, {
      executionLocation: { state: 'running', executionKind: 'local', worktreePath: '/wt/agt-1', branch: 'task/agt-1' } as unknown as TaskInfo['executionLocation'],
    });
    expect(query(fixture, 'commandbar-project')).not.toBeNull();
    expect(query(fixture, 'overview-agent')).not.toBeNull();
    expect(query(fixture, 'deck-worktree')?.textContent).toBe('/wt/agt-1');
    expect(query(fixture, 'deck-branch')?.textContent).toBe('task/agt-1');
  });

  it('leaves out a worktree and branch the card does not have', async () => {
    const fixture = await build(true);
    expect(query(fixture, 'deck-worktree')).toBeNull();
    expect(query(fixture, 'deck-branch')).toBeNull();
  });

  it('emits the toggle, the CLI log and Open in VS Code', async () => {
    const fixture = await build(false);
    const seen: string[] = [];
    fixture.componentInstance.toggleOpen.subscribe(() => seen.push('toggle'));
    fixture.componentInstance.openLog.subscribe(() => seen.push('log'));
    fixture.componentInstance.openInVsCode.subscribe(() => seen.push('vscode'));
    query(fixture, 'deck-toggle')!.click();
    query(fixture, 'deck-cli-log')!.click();
    query(fixture, 'open-in-vscode')!.click();
    expect(seen).toEqual(['toggle', 'log', 'vscode']);
  });

  it.each(['6-completed', '7-archive'])('keeps the agent selection read-only in terminal state %s', async state => {
    const fixture = await build(true, { state });
    const trigger = fixture.nativeElement.querySelector(
      '[data-testid="overview-agent"] [data-testid="chat-compose-model"]') as HTMLButtonElement;
    expect(trigger.disabled).toBe(true);
  });

  it('keeps the agent selection editable before delivery and locked while the agent runs', async () => {
    const trigger = (fixture: Awaited<ReturnType<typeof build>>) => fixture.nativeElement.querySelector(
      '[data-testid="overview-agent"] [data-testid="chat-compose-model"]') as HTMLButtonElement;
    expect(trigger(await build(true)).disabled).toBe(false);
    expect(trigger(await build(true, {}, true)).disabled).toBe(true);
    expect(query(await build(true), 'overview-agent-cli')?.textContent).toContain('Codex');
  });
});
