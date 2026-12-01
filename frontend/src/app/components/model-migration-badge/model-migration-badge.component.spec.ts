import { describe, expect, it, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { of } from 'rxjs';
import { ModelMigrationBadgeComponent } from './model-migration-badge.component';
import { ModelMigrationCatalogStore, type ModelMigrationEntry } from '../../features/cli/model-migrations';
import { CliCatalogStore } from '../../features/cli/catalog';
import type { CliModelInfo } from '../../features/cli';
import { NotificationService } from '@studio/ui/services/notification.service';
import { TaskService } from '../../services/task.service';

/** AGT-2903: proposal-only GPT-6 migration with the mapped-level note on the card badge. */
describe('ModelMigrationBadgeComponent', () => {
  const solMigration: ModelMigrationEntry = {
    from: 'gpt-5.6-sol', to: 'gpt-6-sol', family: 'gpt-sol', safeAuto: false,
    reason: 'Proposal only (TokenEconomy 0.3.6).',
  };
  const lunaMigration: ModelMigrationEntry = {
    from: 'gpt-5.6-luna', to: 'gpt-6-luna', family: 'gpt-luna', safeAuto: false,
    reason: 'Proposal only (TokenEconomy 0.3.6).',
  };
  const sol61Migration: ModelMigrationEntry = {
    from: 'gpt-6-sol', to: 'gpt-6.1-sol', family: 'gpt', safeAuto: false,
    reason: 'Proposal only (TokenEconomy 0.3.7).',
  };
  const retiredMigration: ModelMigrationEntry = {
    from: 'gpt-5.5-sol', to: 'gpt-6-sol', family: 'gpt-sol', safeAuto: true,
    reason: 'Superseded generation.',
  };
  const haikuMigration: ModelMigrationEntry = {
    from: 'claude-haiku-4-5', to: 'claude-haiku-5-5', family: 'claude-haiku', safeAuto: false,
    thinkingLevel: 'low', reason: 'Start with low effort for bounded steps.',
  };
  const notOfferedNote = 'Not offered by the installed codex-cli 0.151.0.';
  const codexModels: CliModelInfo[] = [
    { id: 'gpt-5.5-sol', label: 'GPT-5.5 Sol', multiplier: null, vendor: 'openai', isDefault: false,
      available: false, availabilityNote: notOfferedNote },
    { id: 'gpt-5.5-luna', label: 'GPT-5.5 Luna', multiplier: null, vendor: 'openai', isDefault: false,
      available: false, availabilityNote: notOfferedNote },
    { id: 'gpt-6.1-sol', label: 'GPT-6.1 Sol', multiplier: null, vendor: 'openai', isDefault: false,
      thinkingLevels: ['minimal', 'low', 'medium', 'high', 'xhigh'], defaultThinkingLevel: 'xhigh' },
    { id: 'gpt-6-sol', label: 'GPT-6 Sol', multiplier: null, vendor: 'openai', isDefault: true, thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
    { id: 'gpt-6-luna', label: 'GPT-6 Luna', multiplier: null, vendor: 'openai', isDefault: false, thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max'], defaultThinkingLevel: 'medium' },
    { id: 'gpt-5.6-sol', label: 'GPT-5.6 Sol', multiplier: null, vendor: 'openai', isDefault: false, thinkingLevels: ['low', 'medium', 'high', 'xhigh', 'max', 'ultra'], defaultThinkingLevel: 'medium' },
    { id: 'gpt-5.6-luna', label: 'GPT-5.6 Luna', multiplier: null, vendor: 'openai', isDefault: false, thinkingLevels: ['low', 'medium', 'high', 'xhigh'], defaultThinkingLevel: 'medium' },
  ];

  async function create(inputs: Record<string, unknown>) {
    const tasks = {
      setJobModel: vi.fn().mockReturnValue(of({})),
      applyProjectModelMigration: vi.fn().mockReturnValue(of({ from: 'gpt-5.6-sol', to: 'gpt-6-sol', updatedTaskIds: ['a', 'b'], failedTaskIds: [] })),
    };
    const notifications = { success: vi.fn(), warning: vi.fn(), info: vi.fn(), error: vi.fn() };
    await TestBed.configureTestingModule({
      imports: [ModelMigrationBadgeComponent],
      providers: [
        provideZonelessChangeDetection(),
        { provide: ModelMigrationCatalogStore, useValue: {
          proposalFor: (model: string | null) => [solMigration, lunaMigration, sol61Migration, retiredMigration, haikuMigration].find((m) => m.from === model) ?? null,
        } },
        { provide: CliCatalogStore, useValue: { modelsFor: () => codexModels } },
        { provide: TaskService, useValue: tasks },
        { provide: NotificationService, useValue: notifications },
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(ModelMigrationBadgeComponent);
    for (const [key, value] of Object.entries(inputs)) fixture.componentRef.setInput(key, value);
    await fixture.whenStable();
    return { fixture, component: fixture.componentInstance, tasks, notifications };
  }

  const query = (root: HTMLElement, testId: string) => root.querySelector(`[data-testid="${testId}"]`);

  it('offers the gpt-6-sol proposal for a gpt-5.6-sol ultra pin and changes nothing until Apply', async () => {
    const { fixture, component, tasks } = await create({
      model: 'gpt-5.6-sol', explicit: true, jobId: 'job-1', project: 'Studio',
      cliType: 'codex', thinkingLevel: 'ultra', testId: 'card-migration',
    });
    const root = fixture.nativeElement as HTMLElement;

    expect(query(root, 'card-migration-dot')).toBeTruthy();
    // gpt-5.6-sol offers ultra, so the current pin is not mapped.
    expect(query(root, 'card-migration-level-mapped')).toBeNull();
    expect(component.targetLevel()).toEqual({ level: 'ultra', mappedFrom: null });
    expect(tasks.setJobModel).not.toHaveBeenCalled();
    expect(tasks.applyProjectModelMigration).not.toHaveBeenCalled();
  });

  it('shows an xhigh proposal for a gpt-6-sol ultra pin and preserves the pin until acceptance', async () => {
    const { fixture, component, tasks } = await create({
      model: 'gpt-6-sol', explicit: true, jobId: 'job-61', project: 'Studio',
      cliType: 'codex', thinkingLevel: 'ultra', testId: 'card-migration',
    });
    const root = fixture.nativeElement as HTMLElement;

    expect(query(root, 'card-migration-dot')).toBeTruthy();
    expect(query(root, 'card-migration-level-mapped')).toBeNull();
    expect(component.targetLevel()).toEqual({ level: 'xhigh', mappedFrom: 'ultra' });
    expect(tasks.setJobModel).not.toHaveBeenCalled();
  });

  it('shows the mapped level on the badge and in the proposal when discovery does not offer the pin', async () => {
    const { fixture, component } = await create({
      model: 'gpt-5.6-luna', explicit: true, jobId: 'job-2', project: 'Studio',
      cliType: 'codex', thinkingLevel: 'ultra', testId: 'card-migration',
    });
    const root = fixture.nativeElement as HTMLElement;

    const chip = query(root, 'card-migration-level-mapped');
    expect(chip?.textContent?.trim()).toBe('ultra→xhigh');
    expect(chip?.getAttribute('aria-label')).toBe('Pinned ultra is not offered by gpt-5.6-luna; runs at xhigh.');
    expect(component.targetLevel()).toEqual({ level: 'max', mappedFrom: 'ultra' });
  });

  it('applies per card or per project only on an explicit click', async () => {
    const { fixture, component, tasks, notifications } = await create({
      model: 'gpt-5.6-sol', explicit: true, jobId: 'job-1', project: 'Studio',
      cliType: 'codex', thinkingLevel: 'medium', testId: 'card-migration',
    });
    const event = new MouseEvent('click');

    component.onApply(event);
    expect(tasks.setJobModel).toHaveBeenCalledWith('job-1', 'gpt-6-sol', undefined, undefined, undefined);

    component.onApplyProject(event);
    expect(tasks.applyProjectModelMigration).toHaveBeenCalledWith('Studio', 'gpt-5.6-sol');
    expect(notifications.success).toHaveBeenLastCalledWith('Model updated to gpt-6-sol on 2 cards.');
    fixture.detectChanges();
  });

  it('saves the recommended Claude effort and preserves a hard pin', async () => {
    const { fixture, component, tasks } = await create({
      model: 'claude-haiku-4-5', cliType: 'claude', thinkingLevel: 'medium', pinMode: 'hard', jobId: 'job-haiku',
    });
    component.toggle(new MouseEvent('click'));
    fixture.detectChanges();
    expect(component.targetLevel()?.level).toBe('low');
    component.onApply(new MouseEvent('click'));
    expect(tasks.setJobModel).toHaveBeenCalledWith('job-haiku', 'claude-haiku-5-5', undefined, 'hard', 'low');
  });

  it('reports failed project updates without claiming the migration succeeded', async () => {
    const { component, tasks, notifications } = await create({
      model: 'gpt-5.6-sol', explicit: true, jobId: 'job-1', project: 'Studio',
    });
    const event = new MouseEvent('click');

    tasks.applyProjectModelMigration.mockReturnValue(of({
      from: 'gpt-5.6-sol', to: 'gpt-6-sol', updatedTaskIds: [], failedTaskIds: ['AGT-1'],
    }));
    component.onApplyProject(event);
    expect(notifications.error).toHaveBeenCalledWith('0 cards updated to gpt-6-sol; 1 failed (AGT-1).');
    expect(notifications.success).not.toHaveBeenCalled();

    tasks.applyProjectModelMigration.mockReturnValue(of({
      from: 'gpt-5.6-sol', to: 'gpt-6-sol', updatedTaskIds: ['AGT-2'], failedTaskIds: ['AGT-3'],
    }));
    component.onApplyProject(event);
    expect(notifications.warning).toHaveBeenCalledWith('1 card updated to gpt-6-sol; 1 failed (AGT-3).');
    expect(notifications.success).not.toHaveBeenCalled();
  });

  it('flags a pin the installed CLI does not offer as not offered, not as an update', async () => {
    const { fixture } = await create({
      model: 'gpt-5.5-sol', explicit: true, jobId: 'job-3', project: 'Studio',
      cliType: 'codex', thinkingLevel: 'high', testId: 'card-migration',
    });
    const root = fixture.nativeElement as HTMLElement;

    const trigger = query(root, 'card-migration-dot') as HTMLButtonElement;
    expect(query(root, 'card-migration-not-offered')?.textContent?.trim()).toBe('Not offered');
    expect(trigger.getAttribute('aria-label')).toBe(`${notOfferedNote} Proposed model: gpt-6-sol`);
    expect(trigger.getAttribute('aria-label')).not.toContain('update available');
    trigger.click();
    await fixture.whenStable();
    expect(query(document.body, 'card-migration-not-offered-note')?.textContent?.trim()).toBe(notOfferedNote);
    (fixture.componentInstance as ModelMigrationBadgeComponent).close();
  });

  it('flags a not-offered pin without a proposal as a plain status label', async () => {
    const { fixture } = await create({
      model: 'gpt-5.5-luna', explicit: true, cliType: 'codex', thinkingLevel: 'high', testId: 'card-migration',
    });
    const root = fixture.nativeElement as HTMLElement;

    expect(query(root, 'card-migration-dot')).toBeNull();
    expect(query(root, 'card-migration-not-offered')?.textContent?.trim()).toBe('Not offered');
  });

  it('renders nothing for a non-explicit card', async () => {
    const { fixture } = await create({ model: 'gpt-5.6-sol', explicit: false, cliType: 'codex', thinkingLevel: 'medium' });
    expect((fixture.nativeElement as HTMLElement).querySelector('[data-testid$="-dot"]')).toBeNull();
  });
});
