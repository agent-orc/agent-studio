import { CUSTOM_ELEMENTS_SCHEMA, provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Subject, of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import type { CardDelivery } from '../../../../models/card-delivery.model';
import { TaskService } from '../../../../services/task.service';
import { BatchDetailComponent } from '../../../batch-gate/batch-detail/batch-detail';
import { QuickChangePanelComponent } from '../../components/quick-change-panel/quick-change-panel.component';
import { GitPaneComponent } from '../../components/git-pane/git-pane/git-pane.component';
import { ReleaseGateSectionComponent } from '../../components/release-gate-section/release-gate-section.component';
import { GitPaneService } from '../../services/git-pane.service';
import { LayoutPanesService } from '../../services/layout-panes.service';
import { TaskDeliveryTabComponent } from './delivery';
import { DeliveryChartComponent } from './delivery-chart/delivery-chart';
import { DeliveryStopsComponent } from './delivery-stops/delivery-stops';
import { deliveryFixture } from './testing/delivery.fixture';

async function setup() {
  const replies: Subject<CardDelivery>[] = [];
  const getCardDelivery = vi.fn(() => { const reply = new Subject<CardDelivery>(); replies.push(reply); return reply; });
  const getTaskDependents = vi.fn((id: string) => of([{ id: `waits-on-${id}` }]));
  const git = { commitFiles: signal([{ path: 'src/a.cs' }]), selectedDiffPath: signal<string | null>(null), selectDiffPath: vi.fn() };
  const layout = { openPane: vi.fn() };
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection(), { provide: TaskService, useValue: { getCardDelivery, getTaskDependents } },
    { provide: GitPaneService, useValue: git }, { provide: LayoutPanesService, useValue: layout }] });
  TestBed.overrideComponent(TaskDeliveryTabComponent, { remove: { imports: [BatchDetailComponent, QuickChangePanelComponent, GitPaneComponent, ReleaseGateSectionComponent] },
    add: { schemas: [CUSTOM_ELEMENTS_SCHEMA] } });
  await TestBed.compileComponents();
  const info = signal<{ id: string; projectName: string; state: string; key?: string }>({ id: 'a', projectName: 'P', state: '5-human-review' });
  vi.stubGlobal('ResizeObserver', class { observe = vi.fn(); disconnect = vi.fn(); });
  return { replies, getCardDelivery, getTaskDependents, git, layout, info };
}

describe('TaskDeliveryTabComponent', () => {
  it('keeps the panels while the same card moves, clears them for another card and offers a retry', async () => {
    const { replies, getCardDelivery, info } = await setup();
    const fixture = TestBed.createComponent(TaskDeliveryTabComponent);
    fixture.componentRef.setInput('card', { detail: () => ({ info: info() }), isActiveJob: () => false });
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const panels = () => ['steps', 'chart', 'stops', 'deploys'].filter(id => host.querySelector(`[data-testid="delivery-${id}"]`));
    expect(panels()).toEqual([]);
    replies[0].next(deliveryFixture());
    await fixture.whenStable();
    expect(panels()).toEqual(['steps', 'chart', 'stops', 'deploys']);

    info.update(value => ({ ...value, state: '6-completed' }));
    await fixture.whenStable();
    expect(getCardDelivery).toHaveBeenCalledTimes(2);
    expect(panels()).toHaveLength(4);

    info.set({ id: 'b', projectName: 'P', state: '2-ready' });
    await fixture.whenStable();
    expect(panels()).toEqual([]);
    replies[2].error(new Error('offline'));
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="delivery-failed"] button')!.click();
    await fixture.whenStable();
    replies[3].next({ ...deliveryFixture(), deploys: null });
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="delivery-failed"]')).toBeNull();
    expect(panels()).toEqual(['steps', 'chart', 'stops']);
  });

  it('says that the delivery could not be loaded when the reply carries none, and keeps the rest of the tab', async () => {
    const { replies, info } = await setup();
    const fixture = TestBed.createComponent(TaskDeliveryTabComponent);
    fixture.componentRef.setInput('card', { detail: () => ({ info: info() }), isActiveJob: () => false });
    await fixture.whenStable();
    replies[0].next(undefined as unknown as CardDelivery);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('[data-testid="delivery-failed"]')).not.toBeNull();
    expect(host.querySelector('app-quick-change-panel')).not.toBeNull();
  });

  it('gives the release gate the cards that wait on this one, and reads them once per card', async () => {
    const { getTaskDependents, info } = await setup();
    info.set({ id: 'a', key: 'AGT-1', projectName: 'P', state: '5-human-review' });
    const fixture = TestBed.createComponent(TaskDeliveryTabComponent);
    fixture.componentRef.setInput('card', { detail: () => ({ info: info() }), isActiveJob: () => false });
    await fixture.whenStable();
    const gate = () => (fixture.nativeElement as HTMLElement)
      .querySelector('app-release-gate-section') as HTMLElement & { dependents: { id: string }[] };
    expect(gate().dependents).toEqual([{ id: 'waits-on-a' }]);

    info.update(value => ({ ...value, state: '6-completed' }));
    await fixture.whenStable();
    expect(getTaskDependents).toHaveBeenCalledTimes(1);

    info.set({ id: 'b', key: 'AGT-2', projectName: 'P', state: '5-human-review' });
    await fixture.whenStable();
    expect(gate().dependents).toEqual([{ id: 'waits-on-b' }]);
  });
});

describe('delivery panels', () => {
  it('opens the list of files, a file on the Code tab and a card', async () => {
    const { git, layout } = await setup();
    const fixture = TestBed.createComponent(DeliveryStopsComponent);
    fixture.componentRef.setInput('delivery', deliveryFixture());
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const row = host.querySelectorAll<HTMLElement>('[data-testid="delivery-stop"]')[1];
    expect([...row.querySelectorAll('a')].map(link => link.getAttribute('href'))).toEqual(['#/tasks/AGT-7002', '#/tasks/AGT-6998']);
    expect(row.textContent).toContain('and 3 more');
    const toggle = row.querySelector<HTMLButtonElement>('[data-testid="delivery-stop-files"]')!;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.click();
    await fixture.whenStable();
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    // Only a file of the card's own commits can open there.
    expect([...row.querySelectorAll('.file')].map(file => [file.tagName, file.textContent])).toEqual([['BUTTON', 'src/a.cs'], ['SPAN', 'src/b.cs']]);
    row.querySelector<HTMLButtonElement>('button.file')!.click();
    expect(git.selectDiffPath).toHaveBeenCalledWith('src/a.cs');
    expect(layout.openPane).toHaveBeenCalledWith('code');
    // A file that is already selected stays selected.
    git.selectedDiffPath.set('src/a.cs');
    row.querySelector<HTMLButtonElement>('button.file')!.click();
    expect(git.selectDiffPath).toHaveBeenCalledTimes(1);
  });

  it('leaves the stops out when nothing stopped and says when no agent has worked', async () => {
    await setup();
    const empty: CardDelivery = { ...deliveryFixture(), merge: null, lanes: [] };
        const stops = TestBed.createComponent(DeliveryStopsComponent);
    stops.componentRef.setInput('delivery', empty);
    const chart = TestBed.createComponent(DeliveryChartComponent);
    chart.componentRef.setInput('delivery', empty);
    chart.componentRef.setInput('now', 0);
    await Promise.all([stops.whenStable(), chart.whenStable()]);
    expect((stops.nativeElement as HTMLElement).querySelector('section')).toBeNull();
    expect((chart.nativeElement as HTMLElement).textContent).toContain('No agent has worked on this card yet');
  });
});
