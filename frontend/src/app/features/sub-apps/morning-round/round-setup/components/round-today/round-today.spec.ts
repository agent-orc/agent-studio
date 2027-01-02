import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { SubAppRouteService } from '../../../../services/sub-app-route.service';
import type { RoundProject } from '../../../models/round-project';
import type { RoundRun } from '../../models/round-run';
import { RoundSetupService, type StartAnswer } from '../../services/round-setup.service';
import { RoundTodayComponent } from './round-today';

const project = (id: string): RoundProject => ({ id, name: id, shortCode: id, workspaceId: 'ws', workspaceName: 'W', segment: id });

describe('RoundTodayComponent', () => {
  function setup() {
    const at = new Date().toISOString();
    const run: RoundRun = { id: 'run', startedAtUtc: at, finishedAtUtc: at, startedBy: { kind: 'schedule', name: '' }, tokens: 1, members: [
      { instanceId: 'TMI-2', roleId: 'release-manager', state: 'written', startedAtUtc: at, finishedAtUtc: at, tokens: 1, skills: [] }] };
    const asked: ((answer: StartAnswer) => void)[] = [];
    const service = {
      runs: signal({ state: 'ready', value: [run] }), skills: signal({ state: 'ready', value: [] }), people: signal([]),
      writeAgain: () => new Promise<StartAnswer>(resolve => asked.push(resolve)),
    };
    TestBed.configureTestingModule({ providers: [
      { provide: RoundSetupService, useValue: service }, { provide: SubAppRouteService, useValue: { href: () => '#' } },
    ] });
    const fixture = TestBed.createComponent(RoundTodayComponent);
    const show = async (value: RoundProject) => {
      fixture.componentRef.setInput('project', value);
      await fixture.whenStable();
    };
    const question = () => document.querySelector('[data-testid="round-setup-over"]');
    const ask = () => fixture.nativeElement.querySelector('[data-testid="round-setup-again-TMI-2"]').click();
    const overLimit = async () => {
      asked.shift()!({ kind: 'over-limit', estimatedTokens: 13_500, tokensLeft: 5_000 });
      await new Promise(resolve => setTimeout(resolve));
      await fixture.whenStable();
    };
    return { show, question, ask, overLimit, fixture };
  }

  it('shows the remaining weekly tokens and the cost of the exception before consent', async () => {
    const { show, question, ask, overLimit, fixture } = setup();
    await show(project('first'));
    ask();
    await overLimit();
    expect(question()?.textContent).toContain('5,000 are left this week');
    expect(question()?.textContent).toContain('exceed the budget by 8,500 tokens');
    question()!.querySelector<HTMLButtonElement>('[data-testid="round-setup-over-cancel"]')!.click();
    await fixture.whenStable();
    expect(question()).toBeNull();
  });

  it('closes the question about the weekly budget when the project changes, not when the same project is read again', async () => {
    const { show, question, ask, overLimit } = setup();
    await show(project('first'));
    ask();
    await overLimit();
    expect(question()).not.toBeNull();
    await show(project('first'));
    expect(question()).not.toBeNull();
    await show(project('second'));
    expect(question()).toBeNull();
  });

  it('asks nothing in another project when the answer arrives after the change', async () => {
    const { show, question, ask, overLimit } = setup();
    await show(project('first'));
    ask();
    await show(project('second'));
    await overLimit();
    expect(question()).toBeNull();
    ask();
    await overLimit();
    expect(question(), 'the project shown now can ask').not.toBeNull();
  });
});
