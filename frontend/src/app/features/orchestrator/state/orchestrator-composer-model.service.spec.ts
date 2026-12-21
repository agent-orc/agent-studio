import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { of, Subject } from 'rxjs';
import type { CliModelInfo } from '../../cli';
import { CliCatalogStore } from '../../cli';
import { TaskService } from '../../../services/task.service';
import type { ChatModelAllowList } from '../models/orchestrator.model';
import { OrchestratorComposerModelService } from './orchestrator-composer-model.service';
import { NOT_ALLOWED_REASON, allowedCatalog, resolveComposerSelection } from './orchestrator-composer-model.util';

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

function setup(list: ChatModelAllowList | Subject<ChatModelAllowList>) {
  TestBed.configureTestingModule({
    providers: [
      OrchestratorComposerModelService,
      { provide: CliCatalogStore, useValue: { modelsFor: (cli: string) => cli === 'codex' ? codexCatalog : [], ensure: () => of([]) } },
      { provide: TaskService, useValue: { getOrchestratorChatModelAllowList: () => list instanceof Subject ? list : of(list) } },
    ],
  });
  return TestBed.inject(OrchestratorComposerModelService);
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

  it('replaces an effort outside the list with the CLI default effort', () => {
    expect(resolveComposerSelection(builtin, { cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'xhigh' }))
      .toEqual({ cliType: 'claude', model: 'claude-haiku-5-5', thinkingLevel: 'low' });
  });
});
