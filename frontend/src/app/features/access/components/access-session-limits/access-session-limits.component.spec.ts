import { provideHttpClient } from '@angular/common/http';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { vi } from 'vitest';
import { OperatorAgentsService } from '../../services/operator-agents.service';
import { OperatorSessionLimitsService } from '../../services/operator-session-limits.service';
import { fakeOperatorAgentsService } from '../../testing/operator-fixtures';
import { AccessSessionLimitsComponent } from './access-session-limits.component';

describe('AccessSessionLimitsComponent', () => {
  it('shows the stored limits, keeps edits local and saves the edited limits', async () => {
    const limits = { defaultLifetimeHours: 168, ownerLifetimeHours: null, adminLifetimeHours: 168, idleHours: 24 };
    const service = { limits: signal(limits), busy: signal(false), error: signal(null), load: vi.fn(), save: vi.fn(async () => true),
      request: OperatorSessionLimitsService.prototype.request };
    await TestBed.configureTestingModule({ imports: [AccessSessionLimitsComponent], providers: [provideZonelessChangeDetection(), provideHttpClient(),
      { provide: OperatorSessionLimitsService, useValue: service }, { provide: OperatorAgentsService, useValue: fakeOperatorAgentsService() },
    ] }).compileComponents();
    const fixture = TestBed.createComponent(AccessSessionLimitsComponent);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.textContent).toContain('7 days');
    expect([...host.querySelectorAll('select')].slice(0, 3).map(select => select.value)).toEqual(['168', '0', '168']);
    const idle = host.querySelector<HTMLInputElement>('input[type="number"]')!;
    idle.value = '12'; idle.dispatchEvent(new Event('input'));
    expect(service.save).not.toHaveBeenCalled();
    fixture.detectChanges();
    const sentences = () => [...host.querySelectorAll('[data-testid="step-up-action"]')].map(element => element.textContent!.trim());
    expect(sentences()).toEqual(['You confirm: set the session limits to default 7 days, Owner Until revoked, Admin 7 days, idle 12 hours.']);
    // The limit of one agent is another action with its own confirmation.
    fixture.componentInstance.agentId.set('opa_ops');
    fixture.detectChanges();
    expect(sentences()[1]).toContain('studio-operator');
    expect(fixture.componentInstance.agentPurpose()?.action).toBe('operator-agent.lifetime-limit');
    fixture.componentInstance.agentId.set('');
    fixture.detectChanges();
    [...host.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.trim() === 'Save session limits')!.click();
    await fixture.whenStable();
    expect(service.save).toHaveBeenCalledWith({ ...limits, idleHours: 12 }, undefined, null);
    fixture.destroy();
  });
});
