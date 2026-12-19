import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { SecretRevealComponent } from '../../../../components/secret-reveal/secret-reveal.component';
import { formatAccessTime } from '../../models/access.model';
import {
  DEPLOY_REPORTER_TOKEN_NAME_MAX,
  reporterTokenExpiry,
  type CreatedDeployReporterToken,
} from '../../models/deploy-reporter-token.model';
import { AccessSelectionService } from '../../services/access-selection.service';
import { DeployReporterTokensService } from '../../services/deploy-reporter-tokens.service';

/**
 * Issues a deploy reporter token (AGT-5137). The secret lives only in this
 * component's state: it is shown once, and Done, closing the detail area or
 * leaving the page drops it. A refusal keeps the name and expiry as typed.
 */
@Component({
  selector: 'app-access-deploy-reporter-token-form',
  standalone: true,
  imports: [SecretRevealComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-deploy-reporter-token-form.component.html',
  styleUrl: './access-deploy-reporter-token-form.component.scss',
})
export class AccessDeployReporterTokenFormComponent {
  readonly reporters = inject(DeployReporterTokensService);
  private readonly selection = inject(AccessSelectionService);

  readonly nameMax = DEPLOY_REPORTER_TOKEN_NAME_MAX;
  readonly time = formatAccessTime;
  /** The earliest expiry date: today, which ends at midnight UTC. */
  readonly minExpiry = new Date().toISOString().slice(0, 10);

  readonly name = signal('');
  readonly expiry = signal('');
  readonly error = signal<string | null>(null);
  readonly created = signal<CreatedDeployReporterToken | null>(null);

  /** Why Issue cannot run yet, or `null`; the reason is shown next to the button. */
  readonly missing = computed(() => {
    const name = this.name().trim();
    if (!name) return 'Name the token after the deploy chain that uses it.';
    if (name.length > DEPLOY_REPORTER_TOKEN_NAME_MAX) return `Use at most ${DEPLOY_REPORTER_TOKEN_NAME_MAX} characters.`;
    return null;
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => this.created.set(null));
  }

  async issue(): Promise<void> {
    if (this.missing() || this.reporters.busy()) return;
    this.error.set(null);
    const result = await this.reporters.issue(this.name().trim(), reporterTokenExpiry(this.expiry()));
    if (result.ok) this.created.set(result.value);
    else this.error.set(result.message);
  }

  /** The secret was taken; the token stays listed under Deploy reporter tokens. */
  done(): void {
    this.created.set(null);
    this.selection.close();
  }
}
