import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/pending-button.directive';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { PageSectionComponent } from '../../../../components/page-section/page-section.component';
import { SecretRevealComponent } from '../../../../components/secret-reveal/secret-reveal.component';
import { formatAccessTime } from '../../models/access.model';
import { reporterTokenExpiry } from '../../models/deploy-reporter-token.model';
import { AccessService, accessErrorMessage } from '../../services/access.service';

interface UsageReaderToken {
  id: string;
  name: string;
  projectName: string;
  expiresAt: string | null;
  revokedAt: string | null;
}

interface IssuedUsageReader {
  token: UsageReaderToken;
  secret: string;
}

const PATH = '/api/usage-reader-tokens';

@Component({
  selector: 'app-access-usage-reader-tokens',
  standalone: true,
  imports: [DataGridComponent, GridCellDirective, EmptyStateComponent, SecretRevealComponent, PageSectionComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-usage-reader-tokens.component.html',
  styleUrl: './access-usage-reader-tokens.component.scss',
})
export class AccessUsageReaderTokensComponent implements OnInit {
  private readonly http = inject(HttpClient);
  private readonly confirm = inject(ConfirmDialogService);
  private readonly destroyRef = inject(DestroyRef);
  readonly access = inject(AccessService);
  readonly available = signal(false);
  readonly tokens = signal<UsageReaderToken[]>([]);
  readonly pending = signal<string | null>(null);
  readonly busy = computed(() => this.pending() !== null);
  readonly loaded = signal(false);
  readonly error = signal('');
  readonly creating = signal(false);
  readonly project = signal('');
  readonly name = signal('');
  readonly expiry = signal('');
  readonly issued = signal<IssuedUsageReader | null>(null);
  readonly columns: GridColumn[] = [
    { key: 'name', subKey: 'projectName', header: 'Token / project', role: 'identity' },
    { key: 'expires', header: 'Expires', role: 'meta', width: '12rem', numeric: true },
    { key: 'actions', header: 'Actions', role: 'actions', width: '6rem' },
  ];
  readonly rows = computed(() => this.tokens().filter(token => !token.revokedAt)
    .map(token => ({ ...token, expires: formatAccessTime(token.expiresAt) || 'Never' })));
  readonly rowId = (row: UsageReaderToken) => row.id;
  readonly canIssue = computed(() => !!this.project() && !!this.name().trim() && this.name().trim().length <= 80 && !this.busy());

  constructor() {
    this.destroyRef.onDestroy(() => this.issued.set(null));
  }

  ngOnInit(): void { void this.load(); }

  async load(): Promise<void> {
    if (this.busy()) return;
    this.pending.set('load');
    this.error.set('');
    try {
      this.tokens.set(await firstValueFrom(this.http.get<UsageReaderToken[]>(PATH)));
      this.loaded.set(true);
      this.available.set(true);
    } catch (failure) {
      this.available.set(!(failure instanceof HttpErrorResponse && [401, 403, 404].includes(failure.status)));
      this.error.set(accessErrorMessage(failure, 'Usage reader tokens could not be loaded.'));
    } finally {
      this.pending.set(null);
    }
  }

  async issue(): Promise<void> {
    if (!this.canIssue() || !this.creating() || this.issued()) return;
    this.pending.set('issue');
    this.error.set('');
    try {
      const result = await firstValueFrom(this.http.post<IssuedUsageReader>(PATH, {
        name: this.name().trim(), projectName: this.project(), expiresAt: reporterTokenExpiry(this.expiry()),
      }));
      if (this.destroyRef.destroyed) return;
      this.tokens.update(tokens => [result.token, ...tokens]);
      this.issued.set(result);
    } catch (failure) {
      this.error.set(accessErrorMessage(failure, 'The token could not be issued.'));
    } finally {
      this.pending.set(null);
    }
  }

  done(): void {
    this.issued.set(null);
    this.creating.set(false);
    this.name.set('');
    this.project.set('');
    this.expiry.set('');
  }

  async revoke(row: UsageReaderToken): Promise<void> {
    if (this.busy()) return;
    if (!await this.confirm.confirm({
      title: `Revoke ${row.name}?`,
      message: 'The application will lose access to project usage.',
      confirmLabel: 'Revoke token', kind: 'danger',
    }) || this.busy()) return;
    this.pending.set(row.id);
    this.error.set('');
    try {
      await firstValueFrom(this.http.delete<void>(`${PATH}/${encodeURIComponent(row.id)}`));
      this.tokens.update(tokens => tokens.filter(token => token.id !== row.id));
      if (this.issued()?.token.id === row.id) this.done();
    } catch (failure) {
      this.error.set(accessErrorMessage(failure, 'The token could not be revoked.'));
    } finally {
      this.pending.set(null);
    }
  }
}
