import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { aroundEach, describe, expect, it, vi } from 'vitest';
import { EMPTY, NEVER, Subject, of } from 'rxjs';
import { routePreferenceKeys, withStorageValues } from '../../../../testing/browser-storage';
import type { CreateTaskRequest } from '../../../models/task.model';
import { TaskService } from '../../../services/task.service';
import { CliCatalogStore, type CliModelInfo } from '../../cli';
import { ErrorDialogService } from '../../../services/error-dialog.service';
import { QuotaApiService } from '../../quota';
import { CreateTaskFormService } from './create-task-form.service';

const cleanRoute = {
  ...Object.fromEntries(routePreferenceKeys.map(key => [key, null])),
  defaultCliType: 'codex',
};

describe('CreateTaskFormService', () => {
  // Reproduce the preference inherited from the workbench before starting the form fixture.
  aroundEach(runTest => withStorageValues(localStorage, {
    'defaultModel:codex': 'gpt-5.6-sol',
    'defaultThinkingLevel:codex': 'high',
  }, () => withStorageValues(localStorage, cleanRoute, runTest)));

  it.each([
    { explicit: false, expected: false },
    { explicit: true, expected: true },
  ])('submits visible prefilled values with explicit=$expected', ({ explicit, expected }) => {
    const createJob = vi.fn((request: CreateTaskRequest) => {
      expect(request.title).toBe('Draft');
      return of({ id: 'created' });
    });
    TestBed.configureTestingModule({
      providers: [
        CreateTaskFormService,
        { provide: TaskService, useValue: { createJob } },
        { provide: CliCatalogStore, useValue: { cachedModelsFor: () => undefined } },
        { provide: ErrorDialogService, useValue: {} },
        { provide: QuotaApiService, useValue: {} },
      ],
    });
    const form = TestBed.inject(CreateTaskFormService);
    form.newTitle = 'Draft';
    form.newShortVersion.set('  Please check the receipt.  ');
    form.newSummary = 'The full plan stays separate.';
    form.newModel.set('prefilled-model');
    form.newThinkingLevel.set('high');
    form.modelSelectionExplicit.set(explicit);

    form.submit();

    const request = createJob.mock.calls[0][0] as CreateTaskRequest;
    expect(request.shortVersion).toBe('Please check the receipt.');
    expect(request.summary).toBe('The full plan stays separate.');
    form.cancel();
    expect(form.newShortVersion()).toBe('');
    expect(request.model).toBe('prefilled-model');
    expect(request.thinkingLevel).toBe('high');
    expect(request.modelExplicit).toBe(expected);
    expect(request.thinkingLevelExplicit).toBe(expected);
  });

  it('pins a project model default and clears that pin after a CLI change', () => {
    TestBed.configureTestingModule({
      providers: [
        CreateTaskFormService,
        { provide: TaskService, useValue: { getRegistryProjects: () => of([
          { storageLocation: '/workspace/demo', modelDefault: 'project-model' },
        ]) } },
        { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
        { provide: ErrorDialogService, useValue: {} },
        { provide: QuotaApiService, useValue: {
          getModelRoutingRecommendation: () => of({ model: 'routed-model', thinkingLevel: 'medium' }),
        } },
      ],
    });
    const form = TestBed.inject(CreateTaskFormService);
    form.visible.set(true);
    form.selectProject('/workspace/demo');
    expect(form.newModel()).toBe('project-model');
    expect(form.modelSelectionExplicit()).toBe(true);

    form.onCreateCliTypeChange(form.newCliType() === 'codex' ? 'claude' : 'codex');
    expect(form.modelSelectionExplicit()).toBe(false);
  });

  it.each([
    { source: 'catalogue default', refresh: 'unavailable', settleRefresh: true },
    { source: 'catalogue default', refresh: 'removed', settleRefresh: true },
    { source: 'catalogue default', refresh: 'removed', settleRefresh: false },
    { source: 'catalogue default', refresh: 'empty', settleRefresh: true },
    { source: 'catalogue default', refresh: 'replacement default', settleRefresh: true },
    { source: 'recommendation', refresh: 'removed', settleRefresh: true },
    { source: 'project pin', refresh: 'removed', settleRefresh: true },
  ])('submits the resolved route for $source after $refresh (settled: $settleRefresh)',
    ({ source, refresh, settleRefresh }) => {
      const explicit = source === 'project pin';
      const sol: CliModelInfo = {
        id: 'gpt-6.2-sol', label: 'GPT-6.2 Sol', vendor: 'openai', multiplier: null,
        isDefault: source !== 'recommendation', available: true, defaultThinkingLevel: 'medium',
      };
      const astra: CliModelInfo = {
        id: 'gpt-6.2-astra', label: 'GPT-6.2 Astra', vendor: 'openai', multiplier: null,
        isDefault: refresh === 'replacement default', available: true, defaultThinkingLevel: 'high',
      };
      const refreshedModels = refresh === 'empty' ? [] : [astra];
      if (refresh === 'unavailable') refreshedModels.push({ ...sol, available: false });
      const expectedModel = explicit ? sol : astra.isDefault ? astra : undefined;
      TestBed.configureTestingModule({ providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        CreateTaskFormService,
        { provide: ErrorDialogService, useValue: {} },
        { provide: QuotaApiService, useValue: {
          getModelRoutingRecommendation: (_taskType: string, cli: string) => of(source === 'recommendation' && cli === 'codex'
            ? { model: sol.id, thinkingLevel: 'medium' } : null),
        } },
      ] });
      const http = TestBed.inject(HttpTestingController);
      const form = TestBed.inject(CreateTaskFormService);
      form.open({
        watchPaths: [{ name: 'Demo', path: '/workspace/demo', rootPath: '/workspace/demo' }],
        activeProjects: new Set(['Demo']),
      });
      http.expectOne({ method: 'GET', url: '/api/cli/codex/models' }).flush({
        source: 'test',
        models: [sol, { ...sol, id: 'gpt-5.6-sol', label: 'GPT-5.6 Sol', isDefault: false }],
      });
      http.expectOne({ method: 'GET', url: '/api/v1/projects' }).flush([{
        storageLocation: '/workspace/demo', cliDefault: 'codex', modelDefault: explicit ? sol.id : null,
      }]);
      form.newTitle = 'Draft';
      TestBed.tick();
      expect(form.newModel()).toBe(sol.id);
      expect(form.newThinkingLevel()).toBe('medium');

      TestBed.inject(CliCatalogStore).refresh('codex').subscribe();
      http.expectOne({ method: 'GET', url: '/api/cli/codex/models?refresh=true' }).flush({
        source: 'test', models: refreshedModels,
      });
      if (settleRefresh) {
        TestBed.tick();
        expect(form.newModel()).toBe(expectedModel?.id ?? '');
        expect(form.newThinkingLevel()).toBe(expectedModel?.defaultThinkingLevel ?? null);
      }
      if (source === 'recommendation') {
        form.usePolicySelection();
        expect(form.newModel()).toBe('');
        expect(form.newThinkingLevel()).toBeNull();
      }
      form.submit();

      const create = http.expectOne({ method: 'POST', url: '/api/tasks' });
      expect(create.request.body).toMatchObject({
        title: 'Draft',
        watchPath: '/workspace/demo',
        cliType: 'codex',
        model: expectedModel?.id,
        thinkingLevel: expectedModel?.defaultThinkingLevel,
        modelExplicit: explicit,
        thinkingLevelExplicit: explicit,
      });
      create.flush({ id: 'created' });
      http.verify();
    });

  it('settles defaults when a registry response arrives during open', () => {
    TestBed.configureTestingModule({ providers: [
      CreateTaskFormService,
      { provide: TaskService, useValue: { getRegistryProjects: () => of([
        { storageLocation: '/workspace/demo', modelDefault: 'project-model' },
      ]) } },
      { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
      { provide: ErrorDialogService, useValue: {} },
      { provide: QuotaApiService, useValue: { getModelRoutingRecommendation: () => of({ model: 'policy-model' }) } },
    ] });
    const form = TestBed.inject(CreateTaskFormService);
    form.open({
      watchPaths: [{ name: 'Demo', path: '/workspace/demo', rootPath: '/workspace/demo' }],
      activeProjects: new Set(['Demo']),
    });
    expect(form.defaultsPending()).toBe(false);
    expect(form.newModel()).toBe('project-model');
  });

  it('enables Create when a limited session suppresses the policy suggestion read', () => {
    TestBed.configureTestingModule({ providers: [
      CreateTaskFormService,
      { provide: TaskService, useValue: { getRegistryProjects: () => of([
        { storageLocation: '/workspace/demo', modelDefault: 'project-model' },
      ]) } },
      { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
      { provide: ErrorDialogService, useValue: {} },
      { provide: QuotaApiService, useValue: { getModelRoutingRecommendation: () => EMPTY } },
    ] });
    const form = TestBed.inject(CreateTaskFormService);
    form.open({
      watchPaths: [{ name: 'Demo', path: '/workspace/demo', rootPath: '/workspace/demo' }],
      activeProjects: new Set(['Demo']),
    });
    expect(form.defaultsPending()).toBe(false);
    expect(form.suggestionPending()).toBe(false);
    expect(form.agentPending()).toBe(false);
    expect(form.newModel()).toBe('project-model');
  });

  it.each([EMPTY, of([])])('reports an empty project-default response with a retry path', response => {
    TestBed.configureTestingModule({ providers: [
      CreateTaskFormService,
      { provide: TaskService, useValue: { getRegistryProjects: () => response } },
      { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
      { provide: ErrorDialogService, useValue: {} },
      { provide: QuotaApiService, useValue: { getModelRoutingRecommendation: () => of({ model: 'policy-model' }) } },
    ] });
    const form = TestBed.inject(CreateTaskFormService);
    form.open({
      watchPaths: [{ name: 'Demo', path: '/workspace/demo', rootPath: '/workspace/demo' }],
      activeProjects: new Set(['Demo']),
    });
    expect(form.defaultsPending()).toBe(false);
    expect(form.defaultsError()).toMatch(/project model defaults.*retry/i);
  });

  it('bounds a stalled project-default lookup, explains the failure, and retries', async () => {
    vi.useFakeTimers();
    try {
      const getRegistryProjects = vi.fn()
        .mockReturnValueOnce(NEVER)
        .mockReturnValueOnce(of([{ storageLocation: '/workspace/demo', modelDefault: 'recovered-model' }]));
      TestBed.configureTestingModule({ providers: [
        CreateTaskFormService,
        { provide: TaskService, useValue: { getRegistryProjects } },
        { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
        { provide: ErrorDialogService, useValue: {} },
        { provide: QuotaApiService, useValue: { getModelRoutingRecommendation: () => of({ model: 'policy-model' }) } },
      ] });
      const form = TestBed.inject(CreateTaskFormService);
      form.visible.set(true);
      form.selectProject('/workspace/demo');
      expect(form.agentPending()).toBe(true);

      await vi.advanceTimersByTimeAsync(5_100);
      expect(form.defaultsPending()).toBe(false);
      expect(form.defaultsError()).toMatch(/timed out.*retry/i);

      form.retryProjectDefaults();
      expect(getRegistryProjects).toHaveBeenCalledTimes(2);
      expect(form.defaultsError()).toBeNull();
      expect(form.newModel()).toBe('recovered-model');
      expect(form.agentPending()).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('ignores an old project-default response after switching projects', () => {
    const first = new Subject<{ storageLocation: string; modelDefault: string }[]>();
    const getRegistryProjects = vi.fn()
      .mockReturnValueOnce(first)
      .mockReturnValueOnce(of([{ storageLocation: '/workspace/second', modelDefault: 'second-model' }]));
    TestBed.configureTestingModule({ providers: [
      CreateTaskFormService,
      { provide: TaskService, useValue: { getRegistryProjects } },
      { provide: CliCatalogStore, useValue: { hasFresh: () => true, cachedModelsFor: () => [] } },
      { provide: ErrorDialogService, useValue: {} },
      { provide: QuotaApiService, useValue: { getModelRoutingRecommendation: () => of({ model: 'policy-model' }) } },
    ] });
    const form = TestBed.inject(CreateTaskFormService);
    form.visible.set(true);
    form.selectProject('/workspace/first');
    form.selectProject('/workspace/second');
    first.next([{ storageLocation: '/workspace/first', modelDefault: 'first-model' }]);
    expect(form.newModel()).toBe('second-model');
    expect(form.defaultsError()).toBeNull();
  });
});
