import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, input, signal } from '@angular/core';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { formatAccessTime } from '../../models/access.model';
import {
  displaySignInCode,
  normalizeSignInCode,
  shortThumbprint,
  deviceBindingLabel,
  type TerminalSignInLookup,
} from '../../models/terminal-sign-in.model';
import { lifetimeLabel } from '../../services/operator-session-limits.service';
import { TerminalSignInRouteService } from '../../services/terminal-sign-in-route.service';
import { TerminalSignInService, type TerminalSignInChoice } from '../../services/terminal-sign-in.service';

/**
 * Confirm terminal sign-in (ES-3, decision ES-D2 option S2). The Owner
 * compares the code with the terminal, sees the device, whether its key is
 * known, the requesting address and whether it matches this browser's, the
 * requested action classes (removable, never addable) and the lifetime, and
 * confirms with a fresh second factor. A link carries the code; it still
 * needs the explicit "this code is on my terminal now" tick.
 */
@Component({
  selector: 'app-terminal-sign-in-confirm',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AppTooltipDirective, OwnerStepUpComponent, StatusIndicatorComponent],
  templateUrl: './terminal-sign-in-confirm.component.html',
  styleUrl: './terminal-sign-in-confirm.component.scss',
})
export class TerminalSignInConfirmComponent implements OnInit {
  /** The code the confirmation link carried, already normalized; null when the Owner types it. */
  readonly linkCode = input<string | null>(null);

  readonly signIn = inject(TerminalSignInService);
  private readonly route = inject(TerminalSignInRouteService);
  /** The clock the code expiry is read against; ticks while the page is open. */
  private readonly now = signal(Date.now());

  readonly time = formatAccessTime;
  readonly lifetimeLabel = lifetimeLabel;
  readonly allowedLifetimes = computed(() => this.lookup()?.agents.find(agent => agent.id === this.agentId())?.lifetimeHours ?? this.lookup()?.lifetimeHours ?? [8]);
  readonly display = displaySignInCode;
  readonly thumb = shortThumbprint;
  readonly binding = deviceBindingLabel;

  /** True when the Owner types the code instead of using the link's. */
  readonly manual = signal(true);
  readonly codeInput = signal('');
  /** The code the shown details belong to. */
  readonly checkedCode = signal<string | null>(null);
  readonly codeMatches = signal(false);
  readonly agentId = signal<string | null>(null);
  readonly removed = signal<ReadonlySet<string>>(new Set());
  readonly lifetime = signal(8);

  readonly lookup = computed(() => this.signIn.lookup());
  readonly known = computed(() => {
    const found = this.lookup();
    const agent = this.agentId();
    return !!found && !!agent && found.knownForAgentIds.includes(agent);
  });
  readonly requestedAgentMissing = computed(() => {
    const found = this.lookup();
    return !!found?.requestedAgent && !found.requestedAgentId;
  });
  /** Unknown key and another network together are what a phishing attempt looks like. */
  readonly suspicious = computed(() => !!this.lookup() && !this.known() && !this.lookup()!.addressMatches);
  readonly keptClasses = computed(() =>
    (this.lookup()?.requestedClasses ?? []).filter(actionClass => !this.removed().has(actionClass.id)).map(actionClass => actionClass.id));
  /** No active operator agent exists, so no sign-in can be confirmed until the Owner creates one. */
  readonly noAgents = computed(() => this.lookup()?.agents.length === 0);
  readonly expired = computed(() => {
    const found = this.lookup();
    return !!found && (found.state === 'expired' || Date.parse(found.expiresAt) <= this.now());
  });
  /** Why Confirm is grey, as the next step to take; null while it can be chosen. */
  readonly confirmBlocker = computed<string | null>(() => {
    if (!this.lookup()) return null;
    if (this.expired()) return 'The code has expired. Run studio-op login again and check the new code.';
    if (this.signIn.busy()) return 'Waiting for Studio to answer.';
    if (!this.agentId()) return 'Choose an operator agent.';
    if (!this.manual() && !this.codeMatches()) return 'Compare the code with your terminal and tick "This code is on my terminal now".';
    return null;
  });
  readonly canConfirm = computed(() => !!this.lookup() && !this.noAgents() && this.confirmBlocker() === null);
  /** What the page sends once an operator agent is chosen. */
  readonly choice = computed<TerminalSignInChoice | null>(() => {
    const code = this.checkedCode();
    const agent = this.agentId();
    return this.lookup() && code && agent
      ? { code, operatorAgentId: agent, classes: this.keptClasses(), lifetimeHours: this.lifetime() } : null;
  });
  readonly purpose = computed<StepUpTarget | null>(() => {
    const choice = this.choice();
    const found = this.lookup();
    if (!choice || !found) return null;
    const agent = found.agents.find(candidate => candidate.id === choice.operatorAgentId)?.name ?? choice.operatorAgentId;
    const classes = found.requestedClasses.filter(actionClass => choice.classes.includes(actionClass.id)).map(actionClass => actionClass.title);
    return {
      ...this.signIn.confirmRequest(choice), action: STEP_UP_ACTIONS.operatorSignInConfirm,
      sentence: `You confirm: sign in ${found.deviceLabel} as ${agent}, lifetime ${lifetimeLabel(choice.lifetimeHours)}, with ${classes.length ? classes.join(', ') : 'no action classes'}.`,
    };
  });
  readonly factorAcceptedText = computed(() => {
    const blocker = this.confirmBlocker();
    return blocker ? `Second factor verified. Still open: ${blocker}` : 'Second factor verified - now choose Confirm sign-in.';
  });
  readonly codeReady = computed(() => normalizeSignInCode(this.codeInput()) !== null);

  constructor() {
    const clock = setInterval(() => { if (this.lookup()) this.now.set(Date.now()); }, 5000);
    inject(DestroyRef).onDestroy(() => clearInterval(clock));
  }

  ngOnInit(): void {
    this.signIn.reset();
    const code = this.linkCode();
    if (code) {
      this.manual.set(false);
      void this.check(code);
    }
  }

  async find(event?: Event): Promise<void> {
    event?.preventDefault();
    const code = normalizeSignInCode(this.codeInput());
    if (code && !this.signIn.busy()) await this.check(code);
  }

  /** Types the code after a link whose code could not be used. */
  enterCode(): void {
    this.signIn.reset();
    this.manual.set(true);
    this.checkedCode.set(null);
    this.codeMatches.set(false);
  }

  setAgent(value: string): void {
    this.agentId.set(value || null);
    const selected = this.lookup()?.agents.find(agent => agent.id === value);
    this.lifetime.set(selected?.defaultLifetimeHours ?? this.lookup()?.defaultLifetimeHours ?? 8);
  }

  toggleClass(id: string, kept: boolean): void {
    this.removed.update(current => {
      const next = new Set(current);
      if (kept) next.delete(id); else next.add(id);
      return next;
    });
  }

  setLifetime(value: string): void {
    const hours = Number(value);
    if (this.allowedLifetimes().includes(hours)) this.lifetime.set(hours);
  }

  async confirm(): Promise<void> {
    const choice = this.choice();
    if (choice && this.canConfirm()) await this.signIn.confirm(choice);
  }

  async deny(): Promise<void> {
    const code = this.checkedCode();
    if (code && !this.signIn.busy()) await this.signIn.deny(code);
  }

  close(): void {
    this.signIn.reset();
    this.route.close();
  }

  /** Opens Settings > Access; with a section anchor, scrolls to it once the Access page renders it. */
  openAccess(section?: string): void {
    this.signIn.reset();
    this.route.request.set(null);
    window.location.hash = '#/workspace/settings/access';
    if (section) scrollWhenRendered(section);
  }

  private async check(code: string): Promise<void> {
    this.checkedCode.set(code);
    const found = await this.signIn.find(code);
    if (found) this.prefill(found);
  }

  private prefill(found: TerminalSignInLookup): void {
    this.now.set(Date.now());
    this.agentId.set(found.requestedAgentId ?? (found.agents.length === 1 ? found.agents[0].id : null));
    this.removed.set(new Set());
    this.lifetime.set(found.defaultLifetimeHours);
  }

}

/** The Access page loads its sections after navigation; try for about three seconds, then leave the page at its top. */
function scrollWhenRendered(anchor: string, attempts = 30): void {
  const target = document.getElementById(anchor);
  if (target) target.scrollIntoView({ block: 'start' });
  else if (attempts > 0) setTimeout(() => scrollWhenRendered(anchor, attempts - 1), 100);
}
