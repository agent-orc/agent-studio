import { inject, type Provider } from '@angular/core';
import { map } from 'rxjs';
import { WORKSPACE_DIRECTORY, type WorkspaceDirectory } from '../core/workspace/workspace-directory.port';
import { TaskService } from './task.service';

/**
 * Binds the core workspace directory port to the existing registry request
 * and the silent task refresh (frontend layering F03). The application root
 * installs it once in `app.config.ts`; the registry client card rebinds it.
 */
export const WORKSPACE_DIRECTORY_PROVIDER: Provider = {
  provide: WORKSPACE_DIRECTORY,
  useFactory: (): WorkspaceDirectory => {
    const tasks = inject(TaskService);
    return {
      workspaceNames: () => tasks.getRegistryWorkspaces().pipe(
        map(entries => (entries ?? []).map(entry => entry.displayName)),
      ),
      refresh: () => tasks.refresh(true),
    };
  },
};
