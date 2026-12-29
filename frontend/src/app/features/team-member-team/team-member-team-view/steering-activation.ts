import type { HttpClient } from '@angular/common/http';
import { computed, signal, type WritableSignal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { stepUpErrorCode } from '../../../services/step-up-error';
import type { SteeringActivationPreview } from './team-member-team.model';

interface SteeringHost {
  http: HttpClient;
  workspaceId: () => string;
  workspaceName: () => string;
  owner: () => boolean;
  busy: WritableSignal<string>;
  error: WritableSignal<string>;
  /** `what` completes "You confirm: …" when the request needs a second factor. */
  failed: (failure: unknown, fallback: string, what: string) => void;
  activated: () => void;
}

/** The two steps of the Steering activation on the Agent roles page: preview its scope, then confirm exactly that preview. */
export function steeringActivation(host: SteeringHost) {
  const preview = signal<SteeringActivationPreview | null>(null);
  const current = computed(() => {
    const value = preview();
    return host.owner() && value?.workspaceId === host.workspaceId() ? value : null;
  });
  const root = (workspace: string) => `/api/workspaces/${encodeURIComponent(workspace)}/team-members/steering/`;

  async function load(): Promise<void> {
    const workspace = host.workspaceId();
    preview.set(null);
    host.busy.set('Preview Steering activation');
    host.error.set('');
    try {
      const value = await firstValueFrom(host.http.get<SteeringActivationPreview>(root(workspace) + 'activation-preview'));
      if (workspace === host.workspaceId()) preview.set(value);
    } catch (failure) {
      host.failed(failure, 'The Steering preview could not be loaded.', 'preview the Steering activation');
    } finally { host.busy.set(''); }
  }

  async function confirm(): Promise<void> {
    const value = current();
    if (!value?.confirmation || host.busy()) return;
    const what = `activate Steering in ${host.workspaceName()}`;
    host.busy.set('Confirm Steering activation');
    host.error.set('');
    try {
      await firstValueFrom(host.http.post(root(value.workspaceId) + 'activate', { steeringConfirmation: value.confirmation }));
      preview.set(null);
      host.activated();
    } catch (failure) {
      if (stepUpErrorCode(failure) === 'steering-preview-required') preview.set(null);
      host.failed(failure, 'Steering could not be activated.', what);
    } finally { host.busy.set(''); }
  }

  return { current, load, confirm, clear: () => preview.set(null) };
}
