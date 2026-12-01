import { stepUpMessage } from '../../../../services/step-up-error';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/index';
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

  ngOnInit(): void { void this.load(); }

  async load(): Promise<void> {
    try { this.windows.set(await firstValueFrom(this.http.get<BreakGlassWindow[]>(`${URL}/windows`))); }
    catch { this.error.set('Break-glass windows could not be loaded.'); }
  }

  async issue(): Promise<void> {
    await this.mutate(async () => {
      const result = await firstValueFrom(this.http.post<{ credential: string }>(`${URL}/credential`, {}));
      this.issued.set(result.credential);
    });
  }

  async open(): Promise<void> {
    await this.mutate(async () => {
      await firstValueFrom(this.http.post(`${URL}/windows`, {
        credential: this.credential().trim(),
        sessionIds: this.sessions().split(',').map(value => value.trim()).filter(Boolean),
        project: this.project().trim(),
        lifetimeHours: this.hours(),
      }));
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
