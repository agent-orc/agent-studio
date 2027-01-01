import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { ConfirmDialogService } from '@studio/ui/services/confirm-dialog.service';
import { EmptyStateComponent } from '@studio/ui/components/empty-state/empty-state.component';
import { DataGridComponent, GridCellDirective, type GridColumn } from '../../../../components/data-grid';
import { formatAccessTime, principalName } from '../../models/access.model';
import { REPORTER_TOKEN_USES } from '../../models/deploy-reporter-token.model';
import { ACCESS_CLOCK } from '../../services/access-clock';
import { AccessService } from '../../services/access.service';
import { DeployReporterTokensService } from '../../services/deploy-reporter-tokens.service';

export interface ReporterTokenRow {
  id: string;
  name: string;
  /** `Created by <name>`, the quieter line under the token name. */
  createdBy: string;
  scope: string;
  use: string;
  created: string;
  expires: string;
  expired: boolean;
}

/**
 * The deploy reporter tokens the Owner issued, newest first, each revocable after a confirmation. The parent
 * loads them and shows the section only after the server answered as for
 * the Owner.
 */
@Component({
  selector: 'app-access-deploy-reporter-tokens',
  standalone: true,
  imports: [DataGridComponent, EmptyStateComponent, GridCellDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-deploy-reporter-tokens.component.html',
  styleUrl: './access-deploy-reporter-tokens.component.scss',
})
export class AccessDeployReporterTokensComponent {
  readonly reporters = inject(DeployReporterTokensService);
  private readonly access = inject(AccessService);
  private readonly confirmDialog = inject(ConfirmDialogService);
  private readonly now = inject(ACCESS_CLOCK);

  /** The last revoke failure, shown above the grid until the next attempt. */
  readonly revokeError = signal<string | null>(null);

  readonly columns: GridColumn[] = [
    { key: 'name', subKey: 'createdBy', header: 'Token', role: 'identity' },
    { key: 'use', header: 'Use', role: 'meta', width: '13rem' },
    { key: 'created', header: 'Created', role: 'meta', width: '12rem', numeric: true },
    { key: 'expires', header: 'Expires', role: 'meta', width: '12rem', numeric: true },
    { key: 'actions', header: 'Actions', role: 'actions', width: '6rem' },
  ];

  readonly rows = computed<ReporterTokenRow[]>(() => {
    const overview = this.access.overview();
    const now = this.now();
    return this.reporters.tokens().map(token => ({
      id: token.id,
      name: token.name,
      scope: token.scopes[0],
      use: REPORTER_TOKEN_USES.find(use => use.scope === token.scopes[0])?.label ?? token.scopes[0],
      createdBy: token.createdBy ? `Created by ${principalName('user', token.createdBy, overview)}` : '',
      created: formatAccessTime(token.createdAt),
      expires: formatAccessTime(token.expiresAt) || 'Never',
      expired: !!token.expiresAt && Date.parse(token.expiresAt) <= now,
    }));
  });

  readonly rowId = (row: ReporterTokenRow) => row.id;
  readonly rowLabel = (row: ReporterTokenRow) => row.name;
  readonly rowTestId = (row: ReporterTokenRow) => `access-deploy-reporter-token-${row.id}`;
  readonly muted = (row: ReporterTokenRow) => row.expired;

  async revoke(row: ReporterTokenRow): Promise<void> {
    if (this.reporters.busy()) return;
    const confirmed = await this.confirmDialog.confirm({
      title: `Revoke ${row.name}?`,
      message: row.scope === 'quick'
        ? 'No new quick change goes to Master through Studio until studio-quick has a new token. A quick change that is already live stays live.'
        : 'A deploy chain that sends this token can no longer report deploys to Studio. This cannot be undone.',
      confirmLabel: 'Revoke token',
      kind: 'danger',
    });
    if (!confirmed) return;
    this.revokeError.set(null);
    const result = await this.reporters.revoke(row.id);
    if (!result.ok) this.revokeError.set(result.message);
  }
}
