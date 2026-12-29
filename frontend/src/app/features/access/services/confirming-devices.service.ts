import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { STEP_UP_ACTIONS, type StepUpAction, type StepUpTarget } from '../../../models/step-up.model';
import { AuthSessionState } from '../../../services/auth.service';
import { stepUpMessage } from '../../../services/step-up-error';

const devicesUrl = '/api/auth/confirming-devices';

interface Device { id: string; markedAt: string; current: boolean }
export interface DeviceRequest {
  id: string;
  action: StepUpAction;
  operation?: string;
  method: string;
  path: string;
  query?: string;
  body?: string;
  expiresAt: string;
}
interface Factor { id: string; name: string; securityKey: boolean }
interface Overview { factors?: Factor[]; devices: Device[]; hasSecurityKey: boolean; requests: DeviceRequest[] }

@Injectable()
export class ConfirmingDevicesService {
  private readonly http = inject(HttpClient);
  private readonly auth = inject(AuthSessionState);
  readonly overview = signal<Overview | null>(null);
  readonly current = computed(() => this.overview()?.devices.some(device => device.current) ?? false);
  readonly requests = computed(() => this.overview()?.requests ?? []);
  readonly pending = signal<StepUpTarget | null>(null);
  readonly error = signal('');
  readonly busy = signal(false);
  readonly notice = signal('');
  readonly result = signal('');
  private loadVersion = 0;

  async load(): Promise<void> {
    const version = ++this.loadVersion;
    const status = this.auth.status();
    if (status?.user?.role !== 'owner' || status.profile !== 'networked' || status.standaloneTaskServer) {
      this.overview.set(null);
      this.result.set('');
      return;
    }
    try {
      const overview = await firstValueFrom(this.http.get<Overview>(devicesUrl));
      if (version === this.loadVersion && status.user.id === this.auth.status()?.user?.id) this.overview.set(overview);
    } catch {
      if (version === this.loadVersion) this.overview.set(null);
    }
  }

  mark(): void {
    this.prepare({ action: STEP_UP_ACTIONS.deviceMark, method: 'POST', url: devicesUrl, body: {},
      sentence: 'You confirm: allow this browser to confirm sensitive changes to your account.' });
  }

  remove(device: Device): void {
    this.prepare({ action: STEP_UP_ACTIONS.deviceRemove, method: 'DELETE', url: devicesUrl + '/' + device.id,
      sentence: 'You confirm: remove the confirming device marked ' + new Date(device.markedAt).toLocaleString('en-GB') + '.' });
  }

  removeFactor(factor: Factor): void {
    this.prepare({ action: STEP_UP_ACTIONS.factorRemove, method: 'DELETE', url: '/api/auth/factors/' + encodeURIComponent(factor.id),
      sentence: 'You confirm: remove the second factor ' + factor.name + '.' });
  }

  private prepare(target: StepUpTarget): void {
    this.error.set('');
    this.notice.set('');
    this.pending.set(target);
  }

  async verified(): Promise<void> {
    const target = this.pending();
    if (!target || this.busy()) return;
    this.busy.set(true);
    try {
      await firstValueFrom(this.http.request(target.method, target.url, { body: target.body }));
      this.notice.set(target.action === STEP_UP_ACTIONS.deviceMark ? 'This browser can now confirm requests.'
        : target.action === STEP_UP_ACTIONS.factorRemove ? 'Second factor removed.' : 'Confirming device removed.');
    } catch (error) {
      this.error.set(stepUpMessage(error, 'The device could not be updated. Check your connection and refresh.'));
    } finally {
      this.pending.set(null);
      await this.load();
      this.busy.set(false);
    }
  }
}
