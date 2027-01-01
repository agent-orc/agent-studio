import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { CliCatalogStore } from '../../../cli';
import { TaskService } from '../../../../services/task.service';
import type { ChatModelAllowList } from '../../models/orchestrator.model';
import { OrchestratorComposerModelService } from '../../state/orchestrator-composer-model.service';
import { OrchestratorChatModelSourceComponent } from './orchestrator-chat-model-source.component';

const LIST: ChatModelAllowList = {
  entries: [{ cliType: 'claude', models: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5'],
    thinkingLevels: ['low', 'medium', 'high'] }],
  default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' },
};

function render() {
  const save = vi.fn((contextKey: string, override: unknown) => of({ contextKey, override }));
  TestBed.configureTestingModule({
    providers: [
      { provide: CliCatalogStore, useValue: { modelsFor: () => [], ensure: () => of([]) } },
      { provide: TaskService, useValue: {
        getOrchestratorChatModelAllowList: () => of(LIST),
        getOrchestratorChatModelOverride: (contextKey: string) => of({ contextKey, override: null }),
        setOrchestratorChatModelOverride: save,
      } },
    ],
  });
  const model = TestBed.inject(OrchestratorComposerModelService);
  model.openConversation('project:alpha');
  const fixture = TestBed.createComponent(OrchestratorChatModelSourceComponent);
  fixture.detectChanges();
  const element = fixture.nativeElement as HTMLElement;
  const query = (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  return { fixture, model, save, query };
}

describe('OrchestratorChatModelSourceComponent', () => {
  it('names the default model for the Studio chat without a reset', () => {
    const { query } = render();

    expect(query('orch-chat-model-source')?.textContent).toContain('claude-opus-5-5 · low · default chat model');
    expect(query('orch-chat-model-reset')).toBeNull();
  });

  it('names the member model, offers the way back after a switch and clears the switch on click', () => {
    const { fixture, model, save, query } = render();
    model.setMember({ cliType: 'claude', model: 'claude-sonnet-5-5', thinkingLevel: 'medium' }, 'Quinn');
    fixture.detectChanges();
    expect(query('orch-chat-model-source')?.textContent).toContain("claude-sonnet-5-5 · medium · Quinn's chat model");

    model.commit({ cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'high' });
    fixture.detectChanges();
    expect(query('orch-chat-model-source')?.textContent).toContain('switched for this conversation');
    const reset = query('orch-chat-model-reset')!;
    expect(reset.textContent?.trim()).toBe("Use Quinn's model");

    reset.click();
    fixture.detectChanges();
    expect(save).toHaveBeenLastCalledWith('project:alpha', null);
    expect(query('orch-chat-model-reset')).toBeNull();
    expect(query('orch-chat-model-source')?.textContent).toContain("Quinn's chat model");
  });
});
