import { CUSTOM_ELEMENTS_SCHEMA, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import type { CardConnections } from '../../../../models/card-connections.model';
import { TaskService } from '../../../../services/task.service';
import { CommandDeckComponent } from '../../components/command-deck/command-deck.component';
import { RelationsPaneComponent } from '../../components/relations-pane/relations-pane.component';
import { SkillReceiptsPanelComponent } from '../../components/skill-receipts-panel/skill-receipts-panel.component';
import { TaskRelatedTabComponent } from './related';

const reply = (keys: string[]): CardConnections => ({
  integrationBranch: 'develop', neededFirst: keys.map(key => ({ key, title: key, lane: '2-ready' })), buildsOn: [], repairs: [],
  others: [], subCards: [], hidden: 0, sameFiles: { rule: 'time', cards: [], busyFiles: 0 },
});

async function setup() {
  const replies: Subject<CardConnections>[] = [];
  const getCardConnections = vi.fn(() => { const next = new Subject<CardConnections>(); replies.push(next); return next; });
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), { provide: TaskService, useValue: { getCardConnections } }] });
  TestBed.overrideComponent(TaskRelatedTabComponent, {
    remove: { imports: [CommandDeckComponent, RelationsPaneComponent, SkillReceiptsPanelComponent] }, add: { schemas: [CUSTOM_ELEMENTS_SCHEMA] } });
  await TestBed.compileComponents();
  const info = signal({ id: 'a', key: 'AGT-1', projectName: 'P', title: 'This one', state: '5-human-review' });
  const saved = vi.fn();
  const fixture = TestBed.createComponent(TaskRelatedTabComponent);
  fixture.componentRef.setInput('card', { detail: () => ({ info: info() }), versionPins: () => null, watchPaths: () => [], cliTypeDraft: () => 'claude',
    modelDraft: () => 'm', thinkingLevelDraft: () => null, availableModels: () => [], effectiveRunActive: () => false, fileSaved: { emit: saved } });
  await fixture.whenStable();
  const host = fixture.nativeElement as HTMLElement;
  const keys = () => [...host.querySelectorAll('[data-testid="connections-card"]')].map(box => box.getAttribute('href'));
  return { replies, getCardConnections, info, saved, fixture, host, keys };
}

describe('TaskRelatedTabComponent', () => {
  it('draws again after a relation changed and keeps the drawing until the reply', async () => {
    const { replies, saved, fixture, host, keys } = await setup();
    replies[0].next(reply(['AGT-2']));
    await fixture.whenStable();
    expect(keys()).toEqual(['#/tasks/AGT-2']);

    host.querySelector('app-relations-pane')!.dispatchEvent(new Event('changed'));
    await fixture.whenStable();
    expect(saved).toHaveBeenCalledOnce();
    expect(keys()).toEqual(['#/tasks/AGT-2']);
    replies[1].next(reply(['AGT-2', 'AGT-3']));
    await fixture.whenStable();
    expect(keys()).toEqual(['#/tasks/AGT-2', '#/tasks/AGT-3']);
  });

  it('clears the drawing for another card and offers a retry after a failure', async () => {
    const { replies, getCardConnections, info, fixture, host, keys } = await setup();
    replies[0].next(reply(['AGT-2']));
    await fixture.whenStable();
    info.set({ id: 'b', key: 'AGT-7', projectName: 'P', title: 'Other', state: '2-ready' });
    await fixture.whenStable();
    expect(keys()).toEqual([]);
    replies[1].error(new Error('offline'));
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="technical-details"]')).not.toBeNull();
    host.querySelector<HTMLButtonElement>('[data-testid="connections-failed"] button')!.click();
    await fixture.whenStable();
    expect(getCardConnections).toHaveBeenCalledTimes(3);
    replies[2].next(reply([]));
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="connections-failed"]')).toBeNull();
    expect(host.querySelector('[data-testid="connections-empty"]')?.textContent).toBe('No other card is connected with this one.');
  });
});
