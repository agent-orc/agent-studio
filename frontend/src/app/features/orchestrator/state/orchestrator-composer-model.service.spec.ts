import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { of, Subject, throwError } from 'rxjs';
import type { CliModelInfo } from '../../cli';
import { CliCatalogStore } from '../../cli';
import { TaskService } from '../../../services/task.service';
import type { ChatModelAllowList, ChatModelRoute } from '../models/orchestrator.model';
import { OrchestratorComposerModelService } from './orchestrator-composer-model.service';
import {
  NOT_ALLOWED_REASON, allowedCatalog, composerModelHint, resolveComposerSelection,
} from './orchestrator-composer-model.util';

/** The backend's built-in list (CH-10 update of 19 December 2026). */
const builtin: ChatModelAllowList = {
  entries: [
    { cliType: 'claude', models: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5', 'claude-fable-5-2'], thinkingLevels: ['low', 'medium', 'high'] },
    { cliType: 'codex', models: ['gpt-6.2-sol', 'gpt-6.1-sol', 'gpt-6-astra', 'gpt-6-luna'], thinkingLevels: ['low', 'medium', 'high'] },
    { cliType: 'gemini', models: ['gemini-4-hydrogen-low', 'gemini-4-carbon-low', 'gemini-4-neon-low'], thinkingLevels: [] },
  ],
  default: { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' },
};

const gptOnly: ChatModelAllowList = {
  entries: [{ cliType: 'codex', models: ['gpt-*'], thinkingLevels: ['medium', 'high'] }],
  default: { cliType: 'codex', model: 'gpt-6.2-sol', thinkingLevel: 'medium' },
};

const codexCatalog: CliModelInfo[] = [
  model('gpt-6.2-sol', ['minimal', 'low', 'medium', 'high', 'xhigh'], true),
  model('gpt-6.3-astra', ['low', 'medium', 'high']),
  { ...model('gpt-6-luna', ['low']), available: false },
  model('gpt-5.4-mini', ['low', 'medium']),
];

function model(id: string, thinkingLevels: string[], isDefault = false): CliModelInfo {
  return {
    id,
    label: id.toUpperCase(),
    multiplier: null,
    vendor: 'openai',
    isDefault,
    available: true,
    deprecated: false,
    thinkingLevels,
    defaultThinkingLevel: thinkingLevels.at(-1) ?? null,
  };
}

const quinnSonnet: ChatModelRoute = { cliType: 'claude', model: 'claude-sonnet-5-5', thinkingLevel: 'medium' };

function setup(list: ChatModelAllowList | Subject<ChatModelAllowList>, stored: Record<string, ChatModelRoute> = {}) {
  const saved: [string, ChatModelRoute | null][] = [];
  const tasks = {
    getOrchestratorChatModelAllowList: () => list instanceof Subject ? list : of(list),
    getOrchestratorChatModelOverride: vi.fn((contextKey: string) => of({ contextKey, override: stored[contextKey] ?? null })),
    setOrchestratorChatModelOverride: vi.fn((contextKey: string, route: ChatModelRoute | null) => {
      saved.push([contextKey, route]);
      return of({ contextKey, override: route });
    }),
  };
  TestBed.configureTestingModule({
    providers: [
      OrchestratorComposerModelService,
      { provide: CliCatalogStore, useValue: { modelsFor: (cli: string) => cli === 'codex' ? codexCatalog : [], ensure: () => of([]) } },
      { provide: TaskService, useValue: tasks },
    ],
  });
  const service = TestBed.inject(OrchestratorComposerModelService);
  service.openConversation('task:alpha/AGT-1');
  return Object.assign(service, { saved, api: tasks });
}

describe('OrchestratorComposerModelService', () => {
  it('starts on the allow-list default and offers every listed CLI', () => {
    const service = setup(builtin);

    expect(service.effectiveSelection()).toEqual({ cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' });
    expect(service.selectionSource()).toBe('inherited');
    expect(service.control().cliOptions?.map(option => [option.id, option.disabledReason])).toEqual([
      ['claude', undefined], ['codex', undefined], ['gemini', undefined],
    ]);
  });

  it('disables the CLIs the configured list leaves out with the allow-list reason', () => {
    const options = setup(gptOnly).control().cliOptions;

    expect(options?.find(option => option.id === 'codex')?.disabledReason).toBeUndefined();
    expect(options?.filter(option => option.id !== 'codex').map(option => option.disabledReason))
      .toEqual([NOT_ALLOWED_REASON, NOT_ALLOWED_REASON]);
  });

  it('keeps an allowed explicit choice and ignores one the list refuses', () => {
    const service = setup(builtin);

    service.commit({ cliType: 'codex', model: 'gpt-6.1-sol', thinkingLevel: 'high' });
    expect(service.effectiveSelection()).toEqual({ cliType: 'codex', model: 'gpt-6.1-sol', thinkingLevel: 'high' });
    expect(service.selectionSource()).toBe('explicit');

    service.commit({ cliType: 'codex', model: 'gpt-5.4-mini', thinkingLevel: 'low' });
    expect(service.effectiveSelection().model).toBe('gpt-6.1-sol');
  });

  it('shows the member chat model and lets the backend resolve it on send', () => {
    const service = setup(builtin);

    service.setMember(quinnSonnet, 'Quinn');

    expect(service.effectiveSelection()).toEqual(quinnSonnet);
    expect(service.source()).toBe('member');
    expect(service.sendSelection()).toBeNull();
    expect(composerModelHint(service.effectiveSelection(), service.source(), service.memberName()))
      .toBe("claude-sonnet-5-5 · medium · Quinn's chat model");
  });

  it('switches only the open conversation; the next conversation starts on the member chat model', () => {
    const service = setup(builtin);
    service.setMember(quinnSonnet, 'Quinn');

    service.commit({ cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'high' });
    expect(service.effectiveSelection()).toEqual({ cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'high' });
    expect(service.sendSelection()).toEqual(service.effectiveSelection());
    expect(service.saved).toEqual([['task:alpha/AGT-1', { cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'high' }]]);

    service.openConversation('task:alpha/AGT-2');
    expect(service.effectiveSelection()).toEqual(quinnSonnet);
    expect(service.source()).toBe('member');

    service.openConversation('task:alpha/AGT-1');
    expect(service.effectiveSelection().model).toBe('claude-haiku-5-5');
    expect(service.api.getOrchestratorChatModelOverride).toHaveBeenCalledTimes(2);
  });

  it('reads the switch stored with a conversation and returns to the member model on reset', () => {
    const service = setup(builtin, { 'task:alpha/AGT-9': { cliType: 'codex', model: 'gpt-6-luna', thinkingLevel: 'high' } });
    service.setMember(quinnSonnet, 'Quinn');

    service.openConversation('task:alpha/AGT-9');
    expect(service.effectiveSelection()).toEqual({ cliType: 'codex', model: 'gpt-6-luna', thinkingLevel: 'high' });
    expect(service.source()).toBe('conversation');

    service.resetToMember();
    expect(service.effectiveSelection()).toEqual(quinnSonnet);
    expect(service.saved).toEqual([['task:alpha/AGT-9', null]]);
  });

  it('clears the switch when the person picks what the member would run anyway', () => {
    const service = setup(builtin);
    service.setMember(quinnSonnet, 'Quinn');
    service.commit({ cliType: 'codex', model: 'gpt-6.1-sol', thinkingLevel: 'high' });

    service.commit({ ...quinnSonnet });

    expect(service.source()).toBe('member');
    expect(service.saved.at(-1)).toEqual(['task:alpha/AGT-1', null]);
  });

  it('keeps the previous model when the switch cannot be stored', () => {
    const service = setup(builtin);
    service.api.setOrchestratorChatModelOverride.mockReturnValueOnce(throwError(() => new Error('offline')));

    service.commit({ cliType: 'codex', model: 'gpt-6.1-sol', thinkingLevel: 'high' });

    expect(service.effectiveSelection()).toEqual({ cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'low' });
    expect(service.error()).toBe('Could not switch the model of this conversation.');
  });

  it('sends no model before the list is read, so the backend applies its default', () => {
    const list = new Subject<ChatModelAllowList>();
    const service = setup(list);

    expect(service.effectiveSelection()).toEqual({ cliType: '', model: '', thinkingLevel: null });
    list.next(builtin);
    expect(service.effectiveSelection().model).toBe('claude-opus-5-5');
  });

  it('shows the catalogue of the CLI the picker asked for, cut to the allow-list', () => {
    const service = setup(builtin);

    service.requestCatalog('codex');

    expect(service.catalog().map(item => [item.id, item.thinkingLevels])).toEqual([
      ['gpt-6.2-sol', ['low', 'medium', 'high']],
      ['gpt-6.1-sol', ['low', 'medium', 'high']],
      ['gpt-6-astra', ['low', 'medium', 'high']],
    ]);
  });
});

describe('orchestrator composer model util', () => {
  it('expands a prefix entry over the catalogue and drops models the catalogue marks unavailable', () => {
    expect(allowedCatalog(gptOnly, 'codex', codexCatalog).map(item => [item.id, item.isDefault, item.thinkingLevels]))
      .toEqual([
        ['gpt-6.2-sol', true, ['medium', 'high']],
        ['gpt-6.3-astra', false, ['medium', 'high']],
        ['gpt-5.4-mini', false, ['medium']],
      ]);
  });

  it('lists an agy model without effort even when no catalogue knows it', () => {
    expect(allowedCatalog(builtin, 'agy', []).map(item => [item.id, item.thinkingLevels]))
      .toEqual([
        ['gemini-4-hydrogen-low', []],
        ['gemini-4-carbon-low', []],
        ['gemini-4-neon-low', []],
      ]);
    expect(resolveComposerSelection(builtin, { cliType: 'agy', model: 'gemini-4-neon-low', thinkingLevel: 'high' }))
      .toEqual({ cliType: 'gemini', model: 'gemini-4-neon-low', thinkingLevel: null });
  });

  it('resolves the switch, then the member, then the list default', () => {
    const luna = { cliType: 'codex', model: 'gpt-6-luna', thinkingLevel: 'high' };
    const refused = { cliType: 'claude', model: 'claude-opus-4-8', thinkingLevel: 'low' };

    expect(resolveComposerSelection(builtin, luna, quinnSonnet)).toEqual(luna);
    expect(resolveComposerSelection(builtin, null, quinnSonnet)).toEqual(quinnSonnet);
    expect(resolveComposerSelection(builtin, refused, quinnSonnet)).toEqual(quinnSonnet);
    expect(resolveComposerSelection(builtin, null, refused)).toEqual(builtin.default);
    expect(composerModelHint(builtin.default, 'default', null)).toBe('claude-opus-5-5 · low · default chat model');
    expect(composerModelHint(luna, 'conversation', 'Quinn')).toBe('gpt-6-luna · high · switched for this conversation');
  });

  it('replaces an effort outside the list with the CLI default effort', () => {
    expect(resolveComposerSelection(builtin, { cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'xhigh' }))
      .toEqual({ cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'low' });
  });
});
