import { Injectable, inject } from '@angular/core';
import { REMEDY_ROUTES, executionHostRoute, runnerAccessRoute, type RemedyAction } from '../models/remedy-action.model';
import { projectSettingTopic } from '../models/project-settings-topic.model';
import { withRouteSegment } from '../core/navigation/url-hash.util';
import { TaskReferenceNavigationService } from './task-reference-navigation.service';
// Concrete module paths, not the feature barrels: a barrel would pull the
// shell host components into a root service they render (see
// DossierReferenceNavigationService for the same seam).
// eslint-disable-next-line no-restricted-imports
import { StudioTabStateService } from '../core/navigation/studio-tab-state.service';
// eslint-disable-next-line no-restricted-imports
import { WorkspaceOverlaysService } from '../core/workspace/workspace-overlays.service';

/**
 * AGT-3580 - where a remedy link goes. A readiness remedy or a pickup-hold way
 * out names the owning project setting or Studio surface; this service is the
 * one place that turns that typed action into navigation.
 */
@Injectable({ providedIn: 'root' })
export class RemedyNavigationService {
  private readonly tabs = inject(StudioTabStateService);
  private readonly overlays = inject(WorkspaceOverlaysService);
  private readonly references = inject(TaskReferenceNavigationService);

  /** True when `open` can navigate for this action; API actions are buttons, not links. */
  canOpen(action: RemedyAction | null | undefined): boolean {
    if (!action) return false;
    if (action.kind === 'setting') return Boolean(action.project && action.target);
    if (action.kind !== 'route') return false;
    if (action.target === REMEDY_ROUTES.task) return Boolean(action.taskKey);
    if (action.target === REMEDY_ROUTES.runnerAccess) return Boolean(action.hostId);
    return action.target === REMEDY_ROUTES.executionHosts || action.target === REMEDY_ROUTES.gitHubSettings;
  }

  /** Navigate for a route or setting action. Returns false when nothing was opened. */
  open(action: RemedyAction | null | undefined): boolean {
    if (!action || !this.canOpen(action)) return false;
    if (action.kind === 'setting') {
      this.openProjectSetting(action.project!, action.target);
      return true;
    }
    switch (action.target) {
      case REMEDY_ROUTES.task:
        return this.references.openReferenceOrNotify(action.taskKey!);
      case REMEDY_ROUTES.executionHosts:
        // AGT-3840: a way out that names a host opens its row and capability,
        // not a list that shows the host Online without the held key.
        if (action.hostId) {
          window.location.hash = withRouteSegment(window.location.hash,
            executionHostRoute(action.hostId, action.capability));
          return true;
        }
        this.openWorkspaceSection('remote-hosts');
        return true;
      case REMEDY_ROUTES.runnerAccess:
        window.location.hash = withRouteSegment(window.location.hash, runnerAccessRoute(action.hostId!));
        return true;
      case REMEDY_ROUTES.gitHubSettings:
        this.openWorkspaceSection('github');
        return true;
      default:
        return false;
    }
  }

  /** Open the settings topic that holds the field, focused on the field marked `data-setting-key`. */
  openProjectSetting(projectName: string, settingKey: string): void {
    this.overlays.close();
    this.tabs.open({ kind: 'hub', projectName, section: projectSettingTopic(settingKey), settingKey });
  }

  private openWorkspaceSection(section: 'remote-hosts' | 'github'): void {
    this.overlays.open(section);
    this.tabs.open({ kind: 'workspace-settings' });
  }
}
