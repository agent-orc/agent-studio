import { OwnerStepUpComponent } from '../../../../components/owner-step-up/owner-step-up';
import { ChangeDetectionStrategy, Component, OnInit, computed, effect, inject, signal } from '@angular/core';
import { PendingButtonDirective } from '@studio/ui/components/async-feedback/pending-button.directive';
import { STEP_UP_ACTIONS, type StepUpTarget } from '../../../../models/step-up.model';
import { OperatorAgentsService } from '../../services/operator-agents.service';
import { OperatorSessionLimitsService, SESSION_LIFETIMES, lifetimeLabel, type OperatorSessionLimits } from '../../services/operator-session-limits.service';

@Component({
  selector: 'app-access-session-limits',
  standalone: true,
  imports: [OwnerStepUpComponent, PendingButtonDirective],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './access-session-limits.component.html',
  styleUrl: './access-session-limits.component.scss',
})
export class AccessSessionLimitsComponent implements OnInit {
  readonly service = inject(OperatorSessionLimitsService);
  readonly operators = inject(OperatorAgentsService);
  readonly choices = SESSION_LIFETIMES;
  readonly label = lifetimeLabel;
  readonly draft = signal<OperatorSessionLimits>({ defaultLifetimeHours: 168, ownerLifetimeHours: null, adminLifetimeHours: 168, idleHours: 24 });
  readonly agentId = signal('');
  readonly agentLimit = signal<number | null>(null);
  readonly saved = signal(false);
  readonly limitsPurpose = computed<StepUpTarget>(() => {
    const limits = this.draft();
    return {
      ...this.service.request(limits), action: STEP_UP_ACTIONS.sessionLimitsChange,
      sentence: `You confirm: set the session limits to default ${lifetimeLabel(limits.defaultLifetimeHours)}, Owner ${lifetimeLabel(limits.ownerLifetimeHours)}, Admin ${lifetimeLabel(limits.adminLifetimeHours)}, idle ${limits.idleHours} hours.`,
    };
  });
  readonly agentPurpose = computed<StepUpTarget | null>(() => {
    const id = this.agentId();
    if (!id) return null;
    const name = this.operators.agents().find(agent => agent.id === id)?.name ?? id;
    const limit = this.agentLimit();
    return {
      ...this.service.request(this.draft(), id, limit), action: STEP_UP_ACTIONS.agentLifetimeLimitChange,
      sentence: limit === null ? `You confirm: remove the additional lifetime limit of ${name}.` : `You confirm: limit sessions of ${name} to ${lifetimeLabel(limit)}.`,
    };
  });
  constructor() { effect(() => { const limits = this.service.limits(); if (limits) this.draft.set(limits); }); }
  ngOnInit(): void { void this.service.load(); }
  change(field: keyof OperatorSessionLimits, value: string): void {
    const hours = Number(value);
    this.draft.update(current => ({ ...current, [field]: hours === 0 && field !== 'defaultLifetimeHours' ? null : hours }));
    this.saved.set(false);
  }
  chooseAgent(id: string): void {
    this.agentId.set(id);
    this.agentLimit.set(this.operators.agents().find(agent => agent.id === id)?.lifetimeLimitHours ?? null);
  }
  async save(agent = false): Promise<void> {
    this.saved.set(await this.service.save(this.draft(), agent ? this.agentId() : undefined, this.agentLimit()));
    if (agent && this.saved()) await this.operators.load();
  }
}
