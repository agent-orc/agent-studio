import { stepUpMessage } from '../../../../services/step-up-error';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnInit, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
import { STEP_UP_ACTIONS, sendConfirmed, type StepUpTarget } from '../../../../models/step-up.model';
import { formatAccessTime } from '../../models/access.model';

interface BreakGlassWindow {
  id: string;
  sessionIds: string[];
  project: string;
  openedAt: string;
  expiresAt: string;
  closedAt: string | null;
  reviewCardId: string | null;
}

const URL = '/api/auth/iam/break-glass';

@Component({
  selector: 'app-access-break-glass',
  standalone: true,
  imports: [OwnerStepUpComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-break-glass.html',
  styleUrl: './access-break-glass.scss',
})
export class AccessBreakGlassComponent implements OnInit {
  private readonly http = inject(HttpClient);
  readonly windows = signal<readonly BreakGlassWindow[]>([]);
  readonly credential = signal('');
  readonly issued = signal('');
  readonly sessions = signal('');
  readonly project = signal('');
  readonly hours = signal(2);
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);
  readonly time = formatAccessTime;
  /** The action that waits for its second factor. */
  readonly confirming = signal<'issue' | 'open' | null>(null);
  readonly purpose = computed<StepUpTarget | null>(() => {
    if (this.confirming() === 'issue') return {
      action: STEP_UP_ACTIONS.breakGlassCredentialIssue, method: 'POST', url: `${URL}/credential`, body: {},
      sentence: 'You confirm: issue a new sealed break-glass credential.',
    };
    if (this.confirming() !== 'open') return null;
    const body = {
      credential: this.credential().trim(),
      sessionIds: this.sessions().split(',').map(value => value.trim()).filter(Boolean),
      project: this.project().trim(),
      lifetimeHours: this.hours(),
    };
    // An incomplete window would be refused after the code is spent.
    if (!body.credential || !body.sessionIds.length || !body.project || !(body.lifetimeHours >= 1 && body.lifetimeHours <= 2)) return null;
    return {
      action: STEP_UP_ACTIONS.breakGlassWindowOpen, method: 'POST', url: `${URL}/windows`, body,
      sentence: `You confirm: open a break-glass window of ${body.lifetimeHours} ${body.lifetimeHours === 1 ? 'hour' : 'hours'} for ${body.sessionIds.join(', ')} in ${body.project}.`,
    };
  });

  ngOnInit(): void { void this.load(); }

  async load(): Promise<void> {
    try { this.windows.set(await firstValueFrom(this.http.get<BreakGlassWindow[]>(`${URL}/windows`))); }
    catch { this.error.set('Break-glass windows could not be loaded.'); }
  }

  /** Runs the named action after its second factor is verified. */
  async run(): Promise<void> {
    const purpose = this.purpose();
    if (!purpose) return;
    await this.mutate(async () => {
      if (this.confirming() === 'issue') {
        this.issued.set((await firstValueFrom(sendConfirmed<{ credential: string }>(this.http, purpose))).credential);
        this.confirming.set(null);
        return;
      }
      await firstValueFrom(sendConfirmed(this.http, purpose));
      this.confirming.set(null);
      this.credential.set('');
      this.issued.set('');
      await this.load();
    });
  }

  async close(id: string): Promise<void> {
    await this.mutate(async () => {
      await firstValueFrom(this.http.post(`${URL}/windows/${encodeURIComponent(id)}/close`, {}));
      await this.load();
    });
  }

  private async mutate(action: () => Promise<void>): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    try { await action(); }
    catch (failure) {
      this.error.set(stepUpMessage(failure, 'Break-glass action failed.'));
    } finally { this.busy.set(false); }
  }
}
