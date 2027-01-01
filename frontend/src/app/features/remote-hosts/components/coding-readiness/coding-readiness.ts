import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { AuthService } from '../../../../services/auth.service';
import { codingProofTone, codingReadiness, type CodingOwnerAction } from '../../models/coding-readiness';
import { claudeSignInTarget, signInTarget } from '../../models/provider-auth.model';
import type { RemoteHost } from '../../models/remote-host.model';
import { ClaudeSignInDialogService } from '../../services/claude-sign-in-dialog.service';
import { CodexSignInDialogService } from '../../services/codex-sign-in-dialog.service';

/**
 * Coding readiness of the selected machine (AGT-4399, H3). Every viewer sees each proof's state,
 * age and reason; only the Owner gets the action links, because the join, repository and provider
 * routes they open are Owner-only. Operators see metadata only.
 */
@Component({
  selector: 'app-coding-readiness',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, StatusIndicatorComponent],
  templateUrl: './coding-readiness.html',
  styleUrl: './coding-readiness.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CodingReadinessComponent {
  private readonly auth = inject(AuthService);
  private readonly codexSignIn = inject(CodexSignInDialogService);
  private readonly claudeSignIn = inject(ClaudeSignInDialogService);
  readonly host = input.required<RemoteHost>();
  readonly roles = input<readonly RemoteHost[]>([]);
  readonly now = input.required<number>();
  readonly readiness = computed(() => codingReadiness(this.host(), this.roles(), this.now()));
  readonly owner = computed(() => this.auth.status()?.profile === 'local' || this.auth.status()?.user?.role === 'owner');
  readonly tone = codingProofTone;

  openSignIn(action: CodingOwnerAction): void {
    if (action.kind !== 'sign-in' || !this.owner()) return;
    const runner = this.readiness().runner;
    if (!runner) return;
    if (action.badge.provider === 'codex') {
      this.codexSignIn.open({ ...signInTarget(action.badge, runner.address), runnerId: runner.clientId || action.badge.runnerId });
    } else {
      this.claudeSignIn.open(claudeSignInTarget(action.badge, runner.address));
    }
  }
}
