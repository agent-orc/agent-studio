import { DatePipe } from '@angular/common';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, linkedSignal, output, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { firstValueFrom } from 'rxjs';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { stepUpMessage } from '../../../../services/step-up-error';
import { ConfirmingDevicesService, type DeviceRequest } from '../../services/confirming-devices.service';

@Component({
  selector: 'app-device-requests',
  imports: [DatePipe, OwnerStepUpComponent, PendingButtonDirective],
  templateUrl: './device-requests.html',
  styleUrl: './device-requests.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DeviceRequestsComponent {
  private readonly http = inject(HttpClient);
  readonly devices = inject(ConfirmingDevicesService);
  readonly enroll = output<'totp' | 'passkey'>();
  readonly selected = linkedSignal<readonly DeviceRequest[], string | null>({
    source: this.devices.requests,
    computation: (rows, previous) => rows.find(row => row.id === previous?.value)?.id ?? null,
  });
  readonly busy = signal(false);
  readonly checked = linkedSignal({ source: this.devices.overview, computation: () => false });
  readonly error = signal('');
  readonly result = this.devices.result;
  readonly target = computed<StepUpTarget | null>(() => {
    const item = this.devices.requests().find(row => row.id === this.selected());
    if (!item) return null;
    return {
      method: item.method, url: item.path + (item.query ?? ''), exactBody: item.body ?? '',
      action: item.action, confirmationId: item.id, sentence: 'You confirm: ' + this.title(item) + '.',
    };
  });

  title(item: DeviceRequest): string {
    if (item.operation && item.action === STEP_UP_ACTIONS.operatorApprovalDecide) return 'Approve an operator request';
    switch (item.action) {
      case STEP_UP_ACTIONS.apiTokenCreate: return 'Create an API token';
      case STEP_UP_ACTIONS.roleBindingAdd: return 'Assign a role';
      case STEP_UP_ACTIONS.roleBindingRemove: return 'Remove a role';
      case STEP_UP_ACTIONS.userPasswordReset: return 'Reset a password';
      case STEP_UP_ACTIONS.authenticatorAdd: return 'Set up an authenticator';
      case STEP_UP_ACTIONS.passkeyAdd: return 'Add a passkey';
      case STEP_UP_ACTIONS.factorRemove: return 'Remove a second factor';
      case STEP_UP_ACTIONS.deviceMark: return 'Mark another browser as a confirming device';
      case STEP_UP_ACTIONS.deviceRemove: return 'Remove a confirming device';
      case STEP_UP_ACTIONS.userCreate: return 'Create a user';
      case STEP_UP_ACTIONS.userInvite: return 'Invite a person';
      case STEP_UP_ACTIONS.userAccessWiden: return 'Change a person’s access';
      case STEP_UP_ACTIONS.serviceAccountCreate: return 'Create a service account with a role';
      case STEP_UP_ACTIONS.serviceAccountTokenCreate: return 'Create a service account token';
      case STEP_UP_ACTIONS.groupMembersAdd: return 'Change the members of a group with a role';
      case STEP_UP_ACTIONS.operatorAgentCreate: return 'Create an operator agent with a role';
      default: return item.action;
    }
  }

  details(item: DeviceRequest): string {
    if (!item.body || item.body === '{}') return '';
    try {
      const body = JSON.parse(item.body);
      if (item.action === STEP_UP_ACTIONS.apiTokenCreate && body && Array.isArray(body.projects)
          && !Object.keys(body).some(key => !['role', 'projects', 'name', 'expiresAt'].includes(key))) {
        const scope = body.projects.join(', ');
        return `Name: ${body.name}\nRole: ${body.role}\nProjects: ${scope}\nExpires: ${body.expiresAt ?? 'Server default'}`;
      }
      return JSON.stringify(body, null, 2);
    }
    catch { return item.body; }
  }

  async viewWithKey(): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      if (await this.devices.load('security-key')) this.checked.set(true);
    } catch (error) {
      this.error.set(error instanceof DOMException
        ? 'Security key verification was cancelled or unavailable. Connect your key and try again.'
        : stepUpMessage(error, 'Use your registered security key to view waiting requests.'));
    } finally {
      this.busy.set(false);
    }
  }

  async confirm(): Promise<void> {
    const target = this.target();
    if (!target || this.busy() || this.result()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      if (target.action === STEP_UP_ACTIONS.authenticatorAdd || target.action === STEP_UP_ACTIONS.passkeyAdd) {
        this.enroll.emit(target.action === STEP_UP_ACTIONS.authenticatorAdd ? 'totp' : 'passkey');
      } else {
        const response = await firstValueFrom(this.http.request(target.method, target.url, {
          body: target.exactBody || null, headers: { 'Content-Type': 'application/json' },
        }));
        this.result.set(response ? JSON.stringify(response, null, 2) : 'Request confirmed.');
      }
      this.selected.set(null);
    } catch (error) {
      this.error.set(stepUpMessage(error, 'The action could not be completed. Reload to check the request.'));
    } finally {
      await this.devices.load();
      this.busy.set(false);
    }
  }
}
