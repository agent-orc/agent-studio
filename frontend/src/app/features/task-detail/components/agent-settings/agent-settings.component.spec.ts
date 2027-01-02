import { afterEach, describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import type { TaskInfo } from '../../../../models/task.model';
import { AgentSettingsComponent } from './agent-settings.component';

async function build(overrides: Partial<TaskInfo> = {}, isRunning = false) {
  TestBed.resetTestingModule();
  await TestBed.configureTestingModule({
    imports: [AgentSettingsComponent],
    providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
  }).compileComponents();
  const fixture = TestBed.createComponent(AgentSettingsComponent);
  fixture.componentRef.setInput('job', { id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '2-ready', ...overrides } as TaskInfo);
  fixture.componentRef.setInput('cliTypeDraft', 'codex');
  fixture.componentRef.setInput('modelDraft', 'gpt-6');
  fixture.componentRef.setInput('thinkingLevelDraft', 'high');
  fixture.componentRef.setInput('isRunning', isRunning);
  fixture.detectChanges();
  return fixture;
}

const query = (fixture: Awaited<ReturnType<typeof build>>, testId: string) =>
  fixture.nativeElement.querySelector(`[data-testid="${testId}"]`) as HTMLElement | null;

afterEach(() => TestBed.resetTestingModule());

describe('AgentSettingsComponent (AGT-5859, moved from the deck)', () => {
  it.each(['6-completed', '7-archive'])('keeps the agent selection read-only in terminal state %s', async state => {
    const fixture = await build({ state });
    const trigger = fixture.nativeElement.querySelector(
      '[data-testid="overview-agent"] [data-testid="chat-compose-model"]') as HTMLButtonElement;
    expect(trigger.disabled).toBe(true);
  });

  it('keeps the agent selection editable before delivery and locked while the agent runs', async () => {
    const trigger = (fixture: Awaited<ReturnType<typeof build>>) => fixture.nativeElement.querySelector(
      '[data-testid="overview-agent"] [data-testid="chat-compose-model"]') as HTMLButtonElement;
    expect(trigger(await build()).disabled).toBe(false);
    expect(trigger(await build({}, true)).disabled).toBe(true);
    const blocked = await build();
    blocked.componentRef.setInput('mutationsBlocked', true);
    blocked.detectChanges();
    expect(trigger(blocked).disabled).toBe(true);
    expect(query(await build(), 'overview-agent-cli')?.textContent).toContain('Codex');
  });

  it('shows the level of the client until the card names its own, and a dash for no value', async () => {
    const fixture = await build();
    fixture.componentRef.setInput('thinkingLevelDraft', null);
    fixture.detectChanges();
    expect(query(fixture, 'card-model-level')?.textContent).toBe('–');
    fixture.componentRef.setInput('defaultThinkingLevel', 'medium');
    fixture.componentRef.setInput('availableModels', [{ id: 'gpt-6', label: 'GPT-6' }]);
    fixture.detectChanges();
    expect(query(fixture, 'card-model-level')?.textContent).toBe('medium');
    expect(query(fixture, 'card-model-name')?.textContent).toBe('GPT-6');
  });
});
