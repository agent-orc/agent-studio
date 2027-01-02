import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import type { ProtocolVerdict } from '../protocol-pane/protocol-verdict';
import { TaskSummaryTilesComponent } from './task-summary-tiles.component';

describe('TaskSummaryTilesComponent (AGT-5859)', () => {
  function render(running: boolean) {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(TaskSummaryTilesComponent);
    fixture.componentRef.setInput('info', { id: 'task-1', taskKey: 'ws::task-1', title: 'A task', state: '5-human-review' } as TaskInfo);
    fixture.componentRef.setInput('outcome', { status: 'succeeded', label: 'Succeeded', detail: 'All checks passed.' } as ProtocolVerdict);
    fixture.componentRef.setInput('running', running);
    fixture.detectChanges();
    const opened: string[] = [];
    fixture.componentInstance.openPane.subscribe(pane => opened.push(pane));
    const tile = (id: string) => fixture.nativeElement.querySelector(`[data-testid="task-summary-tile-${id}"]`) as HTMLElement;
    return { opened, tile };
  }

  it('shows a tile that leads to the open tab as text, and the others as buttons', () => {
    const { opened, tile } = render(false);
    expect(tile('now').tagName).toBe('DIV');
    expect(tile('now').textContent).toContain('1 · Now');
    tile('now').click();
    expect(opened).toEqual([]);
    expect(['pipeline', 'proof', 'cost'].map(id => tile(id).tagName)).toEqual(['BUTTON', 'BUTTON', 'BUTTON']);
  });

  it('opens Activity from Now while a run is live', () => {
    const { opened, tile } = render(true);
    tile('now').click();
    expect(opened).toEqual(['activity']);
  });
});
