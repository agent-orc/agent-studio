import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { RoundTeamAnswersComponent } from './round-team-answers';

it('renders a failed answer, the active speaker and the next member', () => {
  const panel = TestBed.createComponent(RoundTeamAnswersComponent);
  panel.componentRef.setInput('context', { memberId: '', cards: [] });
  panel.componentRef.setInput('pending', null);
  panel.componentRef.setInput('question', { id: 'q1', running: true, text: 'What broke?', answers: [
    { status: 'failed', reason: 'Budget exhausted.', member: { name: 'Sam', instanceId: 's' } },
    { status: 'running', member: { name: 'Jordan', instanceId: 'j' } },
    { status: 'waiting', member: { name: 'Lee', instanceId: 'l' } },
  ] });
  const commands: unknown[] = [];
  panel.componentInstance.changeQuestion.subscribe(command => commands.push(command));
  panel.detectChanges();
  const element = panel.nativeElement as HTMLElement;
  expect(element.textContent).toContain('Budget exhausted.');
  expect(element.textContent).toContain('Next');
  const stop = element.querySelector('button')!;
  stop.click();
  expect(commands).toEqual([{ questionId: 'q1', stop: true }]);
  panel.componentRef.setInput('pending', commands[0]);
  panel.detectChanges();
  expect(stop.disabled).toBe(true);
  expect(stop.getAttribute('aria-busy')).toBe('true');
});

it('keeps the same member row when a fresh snapshot moves a skipped member into the queue', () => {
  const panel = TestBed.createComponent(RoundTeamAnswersComponent);
  panel.componentRef.setInput('context', { memberId: '', cards: [] });
  const speaker = { instanceId: 'live', name: 'Jo' };
  const skipped = { instanceId: 'design', name: 'Lee' };
  const late = { instanceId: 'cost', name: 'Kim' };
  const question = { id: 'q1', text: 'Which change first?', running: true };
  const snapshot = (answers: object[]) => {
    panel.componentRef.setInput('question', { ...question, answers });
    panel.detectChanges();
    return Array.from((panel.nativeElement as HTMLElement).querySelectorAll('li'));
  };
  panel.componentRef.setInput('pending', null);
  const initial = snapshot([
    { status: 'running', member: speaker },
    { status: 'skipped', member: late, reason: 'No cost change.' },
    { status: 'skipped', member: skipped, reason: 'No visual change.' },
  ]);
  const extra = initial[2].querySelector('button')!;
  const commands: unknown[] = [];
  panel.componentInstance.changeQuestion.subscribe(command => commands.push(command));
  extra.click();
  const add = { questionId: question.id, askInstanceId: skipped.instanceId };
  expect(commands).toEqual([add]);
  panel.componentRef.setInput('pending', add);
  panel.detectChanges();
  expect(extra.getAttribute('aria-busy')).toBe('true');
  expect(initial[1].querySelector('button')?.hasAttribute('aria-busy')).toBe(false);
  expect(initial[1].querySelector('button')?.disabled).toBe(true);
  panel.componentRef.setInput('pending', null);
  const updated = snapshot([
    { status: 'completed', member: { ...speaker }, text: 'Ask about the interface.' },
    { status: 'running', member: { ...skipped, name: 'Lee Chen' } },
    { status: 'skipped', member: { ...late }, reason: 'No cost change.' },
  ]);
  expect(updated[1]).toBe(initial[2]);
  expect(updated[2]).toBe(initial[1]);
  expect(updated[1].textContent).toContain('Lee Chen');
  expect(updated[1].textContent).toContain('Answering');
  expect(updated[1].querySelector('button')).toBeNull();
  expect(updated[2].querySelector('button')?.disabled).toBe(false);
});
