import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { expect, it } from 'vitest';
import { StudioTabStateService } from '../../../core/navigation/studio-tab-state.service';
import { TaskService } from '../../../services/task.service';
import { WORKSPACE_DIRECTORY_PROVIDER } from '../../../services/workspace-directory.provider';
import { ensureBrowserStorage, withStorageValues } from '../../../../testing/browser-storage';
import { ProjectHubUrlService } from './project-hub-url.service';

ensureBrowserStorage();

it('clears Run steps from the direct link when returning to Deploy and restores both history targets', async () => {
  await withStorageValues(localStorage, { 'atp.studio.tabs.v1': null }, async () => {
    TestBed.configureTestingModule({
      providers: [WORKSPACE_DIRECTORY_PROVIDER, {
        provide: TaskService,
        useValue: { getRegistryWorkspaces: () => of([{ projects: [{ id: 'PROJ-1', displayName: 'Alpha' }] }]) },
      }],
    });
    const urls = TestBed.inject(ProjectHubUrlService);
    const tabs = TestBed.inject(StudioTabStateService);
    const overview = '#/projects/PROJ-1/deploy&filters=active';
    const steps = '#/projects/PROJ-1/deploy?view=steps&filters=active';
    history.replaceState(null, '', steps);
    urls.start();
    TestBed.tick();
    const hub = { kind: 'hub', projectName: 'Alpha' } as const;
    expect(tabs.activeTab()).toMatchObject({ ...hub, section: 'pipeline' });
    tabs.open({ ...hub, section: 'deploy' });
    TestBed.tick();
    expect(location.hash).toBe(overview);

    for (const [hash, section] of [[steps, 'pipeline'], [overview, 'deploy']]) {
      history.replaceState(null, '', hash);
      expect(urls.applyHash(true)).toBe(true);
      TestBed.tick();
      expect(tabs.activeTab()).toMatchObject({ ...hub, section });
      expect(location.hash).toBe(hash);
    }
  });
});
