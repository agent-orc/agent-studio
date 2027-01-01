import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { PROJECT_SETTING_KEYS } from '../models/remedy-action.model';
import { PROJECT_SETTING_TOPICS } from '../models/project-settings-topic.model';
import { RemedyNavigationService } from './remedy-navigation.service';
import { TaskReferenceNavigationService } from './task-reference-navigation.service';
import { StudioTabStateService } from '../core/navigation/studio-tab-state.service';
import { WorkspaceOverlaysService } from '../core/workspace/workspace-overlays.service';

describe('RemedyNavigationService', () => {
  const overlays = { open: vi.fn(), close: vi.fn() };
  const tabs = { open: vi.fn() };

  function service(): RemedyNavigationService {
    TestBed.configureTestingModule({
      providers: [
        provideZonelessChangeDetection(),
        { provide: WorkspaceOverlaysService, useValue: overlays },
        { provide: StudioTabStateService, useValue: tabs },
        { provide: TaskReferenceNavigationService, useValue: { openReferenceOrNotify: vi.fn() } },
      ],
    });
    return TestBed.inject(RemedyNavigationService);
  }

  afterEach(() => {
    overlays.open.mockClear();
    tabs.open.mockClear();
    window.location.hash = '';
  });

  // AGT-3840: "Open Execution Hosts" led to a list that showed the host Online
  // without the held capability; a way out that names a host opens its row.
  it('opens the named host row focused on its capability', () => {
    window.location.hash = '#/board';
    expect(service().open({
      kind: 'route', target: 'execution-hosts', project: 'demo',
      hostId: 'kori-review-01-runner', capability: 'provider-auth:codex',
    })).toBe(true);

    expect(window.location.hash)
      .toBe('#/workspace/settings/environment?host=kori-review-01-runner&capability=provider-auth%3Acodex');
    expect(overlays.open).not.toHaveBeenCalled();
  });

  it('keeps opening the host list when the action names no host', () => {
    expect(service().open({ kind: 'route', target: 'execution-hosts' })).toBe(true);
    expect(overlays.open).toHaveBeenCalledWith('remote-hosts');
    expect(tabs.open).toHaveBeenCalledWith({ kind: 'workspace-settings' });
  });

  it('opens the access page of the named runner, and nothing without one', () => {
    window.location.hash = '#/board';
    const navigation = service();
    expect(navigation.open({ kind: 'route', target: 'runner-access', project: 'demo', hostId: 'runner_abc' })).toBe(true);
    expect(window.location.hash).toBe('#/workspace/settings/access?runner=runner_abc');
    expect(navigation.canOpen({ kind: 'route', target: 'runner-access', project: 'demo' })).toBe(false);
  });

  // AGT-5459: every key except `execution-runner` used to open Repository.
  const EXPECTED_TOPICS: Record<string, string> = {
    'project-name': 'settings/general',
    'short-code': 'settings/general',
    'project-workspace': 'settings/general',
    'repository-url': 'settings/repository',
    'repository-path': 'settings/repository',
    'server-checkout': 'settings/repository',
    'repository-visibility': 'settings/repository',
    'integration-branch': 'settings/repository',
    'commit-co-author': 'settings/repository',
    'execution-runner': 'settings/execution',
    'verify-definition': 'settings/execution',
  };

  it.each(Object.entries(EXPECTED_TOPICS))('opens the topic that contains %s', (settingKey, section) => {
    expect(service().open({ kind: 'setting', target: settingKey, project: 'demo' })).toBe(true);
    expect(tabs.open).toHaveBeenCalledWith({ kind: 'hub', projectName: 'demo', section, settingKey });
  });

  it('lists every remedy key and sends an unlisted one to the overview, not to Repository', () => {
    expect(Object.keys(PROJECT_SETTING_TOPICS).sort()).toEqual(Object.keys(EXPECTED_TOPICS).sort());
    for (const key of Object.values(PROJECT_SETTING_KEYS)) expect(EXPECTED_TOPICS).toHaveProperty(key);

    service().openProjectSetting('demo', 'unlisted-key');
    expect(tabs.open).toHaveBeenCalledWith({ kind: 'hub', projectName: 'demo', section: 'settings', settingKey: 'unlisted-key' });
  });
});
