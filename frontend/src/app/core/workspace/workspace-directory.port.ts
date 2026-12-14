import { InjectionToken } from '@angular/core';
import type { Observable } from 'rxjs';

/**
 * Workspace directory lookup and refresh port (frontend layering F03).
 *
 * Core workspace state needs the registered workspace names and a way to
 * reload registry-backed data after a create, delete or onboarding, but must
 * not know which client serves them. The application root binds this port
 * once in `app.config.ts`; feature code keeps calling `WorkspaceManagerService`.
 */
export interface WorkspaceDirectory {
  /** Display names of the registered workspaces. */
  workspaceNames(): Observable<readonly string[]>;
  /** Reload the registry-backed task data so lists show the mutation. */
  refresh(): void;
}

export const WORKSPACE_DIRECTORY = new InjectionToken<WorkspaceDirectory>('WorkspaceDirectory');
