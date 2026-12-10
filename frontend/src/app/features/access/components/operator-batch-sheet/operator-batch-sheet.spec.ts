import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { OperatorBatchSheetComponent } from './operator-batch-sheet';
import { OperatorBatchesService } from '../../services/operator-batches.service';
import type { OperatorBatch } from '../../models/operator-batch.model';

describe('Operator batch sheet', () => {
  it('selects qualifying items by default and sends only the Owner selection', async () => {
    const batch: OperatorBatch = { id: 'opb_test', actor: 'operator-agent:ops/session:s1', class: 'cards.accept-override',
      instructionSource: 'owner-chat', expiresAt: '2026-11-28T12:00:00Z', state: 'pending',
      items: [0, 1, 2].map(index => ({ index, title: `Card ${index}`, request: { card: `TEST-${index}`, project: 'demo',
        targetLane: '6-completed', reason: 'Owner asked' }, reservation: 'Naming concern', refusal: index === 2 ? 'Review missing' : null,
      state: 'pending', resultReason: null })) };
    const service = { batches: signal([batch]), busy: signal(false), error: signal(null),
      load: vi.fn(() => Promise.resolve()), decide: vi.fn(async () => true) };
    TestBed.configureTestingModule({ imports: [OperatorBatchSheetComponent], providers: [provideHttpClient(),
      provideHttpClientTesting(), provideRouter([]), { provide: OperatorBatchesService, useValue: service }] });
    const fixture = TestBed.createComponent(OperatorBatchSheetComponent);
    fixture.componentInstance.open(batch);
    fixture.detectChanges();
    const inputs = [...document.querySelectorAll('[data-testid=operator-batch-sheet] .batch-sheet__items input[type=checkbox]')] as HTMLInputElement[];
    expect(inputs.map(input => input.checked)).toEqual([true, true, false]);
    expect(inputs[2].disabled).toBe(true);
    const link = document.querySelector('[data-testid=operator-batch-sheet] a') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toContain('#/tasks/TEST-0');
    expect(link.target).toBe('_blank');
    inputs[1].click();
    await fixture.componentInstance.decide(true);
    expect(service.decide).toHaveBeenCalledExactlyOnceWith('opb_test', [0], true);
    window.history.replaceState(null, '', '#/workspace/settings/access?batch=opb_test');
    fixture.componentInstance.close();
    expect(window.location.hash).toBe('#/workspace/settings/access');
    expect(fixture.componentInstance.focused()).toBeNull();
    expect(fixture.componentInstance.selected().size).toBe(0);
    window.history.replaceState(null, '', '/');
  });

  it('selects all selectable items, names why an item cannot be selected, and shows the agent source text (AGT-4743)', () => {
    const refusal = 'The operator agent ops console has no role binding for project Agent Studio. Add one in Settings > Access > Role bindings.';
    const batch: OperatorBatch = { id: 'opb_dialog', actor: 'operator-agent:ops/session:s1', principalName: 'ops console',
      class: 'cards.archive-override', instructionSource: 'unstated', instructionSourceText: 'Owner chat 06.12.2026: archive the stale cards',
      expiresAt: '2026-12-06T22:00:00Z', state: 'pending',
      items: [0, 1, 2].map(index => ({ index, title: `Card ${index}`, request: { card: `AGT-${index}`, project: 'Agent Studio',
        targetLane: '7-archive', reason: 'Unintegrated delivery the Owner asked to drop' }, reservation: null,
        refusal: index === 1 ? refusal : null, state: 'pending', resultReason: null })) };
    const service = { batches: signal([batch]), busy: signal(false), error: signal(null),
      load: vi.fn(() => Promise.resolve()), decide: vi.fn(async () => true) };
    TestBed.configureTestingModule({ imports: [OperatorBatchSheetComponent], providers: [provideHttpClient(),
      provideHttpClientTesting(), provideRouter([]), { provide: OperatorBatchesService, useValue: service }] });
    const fixture = TestBed.createComponent(OperatorBatchSheetComponent);
    fixture.componentInstance.open(batch);
    fixture.componentInstance.toggle(0, false);
    fixture.detectChanges();
    const root = document.querySelector('[data-testid=operator-batch-sheet]')!;
    expect(root.querySelector('[data-testid=operator-batch-source-text]')?.textContent).toContain('Owner chat 06.12.2026: archive the stale cards');
    expect(root.querySelector('[data-testid=operator-batch-refusal]')?.textContent).toContain(refusal);
    const all = root.querySelector('[data-testid=operator-batch-select-all]') as HTMLInputElement;
    expect(all.checked).toBe(false);
    all.click();
    fixture.detectChanges();
    expect([...fixture.componentInstance.selected()].sort()).toEqual([0, 2]);
    expect(all.checked).toBe(true);
    all.click();
    expect(fixture.componentInstance.selected().size).toBe(0);
    fixture.componentInstance.close();
    window.history.replaceState(null, '', '/');
  });
});
