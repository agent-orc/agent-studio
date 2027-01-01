import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, DestroyRef, inject, OnInit, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { LoadingSurfaceComponent, PendingButtonDirective } from '@studio/ui';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { SecretRevealComponent } from '../../../../components/secret-reveal/secret-reveal.component';
import { AccessService, accessErrorMessage } from '../../services/access.service';

interface UsageReaderToken {
  id: string;
  project: string;
  name: string;
  revokedAt: string | null;
}

interface CreatedToken {
  token: UsageReaderToken;
  secret: string;
}

const path = '/api/usage-reader-tokens';

@Component({
  selector: 'app-access-usage-reader-tokens',
  standalone: true,
  imports: [SecretRevealComponent, LoadingSurfaceComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-usage-reader-tokens.component.html',
  styleUrl: './access-usage-reader-tokens.component.scss',
})
export class AccessUsageReaderTokensComponent implements OnInit {
  private readonly http = inject(HttpClient);
  private readonly confirm = inject(ConfirmDialogService);
  private readonly destroy = inject(DestroyRef);
  readonly projects = inject(AccessService).projects;
  readonly tokens = signal<UsageReaderToken[]>([]);
  readonly active = computed(() => this.tokens().filter(token => !token.revokedAt));
  readonly project = signal('');
  readonly name = signal('');
  readonly created = signal<CreatedToken | null>(null);
  readonly error = signal<string | null>(null);
  readonly pending = signal<string | null>(null);
  readonly busy = computed(() => this.pending() !== null);
  readonly canIssue = computed(() => this.projects().some(item => item.id === this.project())
    && this.name().trim().length > 0 && this.name().trim().length <= 80);
  readonly ready = signal(false);

  constructor() {
    this.destroy.onDestroy(() => this.created.set(null));
  }

  ngOnInit(): void {
    void this.perform('load', async () => {
      this.tokens.set(await firstValueFrom(this.http.get<UsageReaderToken[]>(path)));
      this.ready.set(true);
    });
  }

  projectName(id: string): string {
    return this.projects().find(item => item.id === id)?.displayName ?? id;
  }

  async issue(): Promise<void> {
    if (!this.canIssue() || this.busy()) return;
    await this.perform('issue', async () => {
      const result = await firstValueFrom(this.http.post<CreatedToken>(path, { project: this.project(), name: this.name().trim() }));
      this.tokens.update(tokens => [result.token, ...tokens]);
      if (!this.destroy.destroyed) this.created.set(result);
      this.name.set('');
      this.project.set('');
    });
  }

  async revoke(token: UsageReaderToken): Promise<void> {
    if (this.busy()) return;
    if (!await this.confirm.confirm({
      title: `Revoke ${token.name}?`,
      message: 'The application will lose access to project usage.',
      confirmLabel: 'Revoke token',
      kind: 'danger',
    })) return;
    if (this.destroy.destroyed || this.busy() || !this.active().some(item => item.id === token.id)) return;
    await this.perform(token.id, async () => {
      await firstValueFrom(this.http.delete<void>(`${path}/${encodeURIComponent(token.id)}`));
      this.tokens.update(tokens => tokens.filter(item => item.id !== token.id));
      if (this.created()?.token.id === token.id) this.created.set(null);
    });
  }

  private async perform(pending: string, action: () => Promise<void>): Promise<void> {
    this.pending.set(pending);
    this.error.set(null);
    try {
      await action();
    } catch (failure: unknown) {
      this.error.set(accessErrorMessage(failure, 'Usage reader tokens could not be updated.'));
    } finally {
      this.pending.set(null);
    }
  }
}
