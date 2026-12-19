import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { SecretRevealComponent } from '../../../../components/secret-reveal/secret-reveal.component';
import { formatAccessTime } from '../../models/access.model';
import {
  ALL_PROJECTS,
  API_TOKEN_LIFETIMES,
  API_TOKEN_ROLES,
  DEFAULT_API_TOKEN_DAYS,
  STUDIO_OP_CONFIG_PATH,
  STUDIO_OP_TOKEN_PATH,
  studioOpSetupLine,
  type ApiTokenRole,
  type CreatedApiToken,
} from '../../models/api-token.model';
import { AccessSelectionService } from '../../services/access-selection.service';
import { AccessService } from '../../services/access.service';

const HOUR_MS = 60 * 60 * 1000;
const DAY_MS = 24 * HOUR_MS;

/**
 * Creates an API token for a tool such as studio-op (AGT-4748). Each role
 * choice says in one line what the role can do. The new secret is shown once,
 * with a studio-op setup line that writes the config and reads the token from
 * standard input, so the token never lands in a shell argument.
 */
@Component({
  selector: 'app-access-api-token-form',
  standalone: true,
  imports: [SecretRevealComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-api-token-form.component.html',
  styleUrl: './access-api-token-form.component.scss',
})
export class AccessApiTokenFormComponent {
  readonly access = inject(AccessService);
  private readonly selection = inject(AccessSelectionService);

  readonly roles = API_TOKEN_ROLES;
  readonly lifetimes = API_TOKEN_LIFETIMES;
  readonly configPath = STUDIO_OP_CONFIG_PATH;
  readonly tokenPath = STUDIO_OP_TOKEN_PATH;
  readonly time = formatAccessTime;

  readonly name = signal('');
  readonly role = signal<ApiTokenRole>('operator');
  readonly allProjects = signal(true);
  readonly chosen = signal<ReadonlySet<string>>(new Set());
  readonly days = signal<number>(DEFAULT_API_TOKEN_DAYS);
  readonly created = signal<CreatedApiToken | null>(null);
  readonly setupCopied = signal(false);
  readonly setupCopyFailed = signal(false);

  readonly setupLine = computed(() => studioOpSetupLine(window.location.origin));
  readonly projects = computed(() => this.allProjects() ? [ALL_PROJECTS] : [...this.chosen()]);
  /** Why Create cannot run yet, or `null`; the reason is shown next to the button. */
  readonly missing = computed(() => {
    if (!this.name().trim()) return 'Name the token after the tool or host that uses it.';
    if (this.projects().length === 0) return 'Choose at least one project, or all projects.';
    return null;
  });

  toggleProject(id: string, checked: boolean): void {
    this.chosen.update(current => {
      const next = new Set(current);
      if (checked) next.add(id); else next.delete(id);
      return next;
    });
  }

  async create(): Promise<void> {
    if (this.missing() || this.access.busy()) return;
    // The server refuses an expiry past 365 days from its own clock; an hour of margin covers clock skew.
    const lifetime = Math.min(this.days() * DAY_MS, 365 * DAY_MS - HOUR_MS);
    const expiresAt = new Date(Date.now() + lifetime).toISOString();
    const created = await this.access.createApiToken(this.name().trim(), this.role(), this.projects(), expiresAt);
    if (created) this.created.set(created);
  }

  async copySetup(): Promise<void> {
    try {
      await navigator.clipboard.writeText(this.setupLine());
      this.setupCopied.set(true);
      this.setupCopyFailed.set(false);
    } catch {
      this.setupCopyFailed.set(true);
    }
  }

  /** The secret was taken; the token is listed under API tokens from now on. */
  done(): void {
    this.created.set(null);
    this.selection.close();
  }
}
