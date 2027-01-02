import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { TaskInfo } from '../../../../models/task.model';
import { CardFiguresComponent } from './card-figures';
import { cardFigureTiles } from './card-figures.model';
import { cardFigures } from './testing/card-figures-fixtures';

describe('CardFiguresComponent (AGT-5867)', () => {
  it('links each tile to its tab and keeps a plain click on the page', () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(CardFiguresComponent);
    fixture.componentRef.setInput('info', { id: 'task-1', key: 'AGT-7' } as TaskInfo);
    fixture.componentRef.setInput('tiles', cardFigureTiles(cardFigures(), false, 'Opus'));
    fixture.detectChanges();
    const opened: string[] = [];
    fixture.componentInstance.openPane.subscribe(pane => opened.push(pane));
    const links = [...(fixture.nativeElement as HTMLElement).querySelectorAll('a')];
    expect(links.map(link => link.getAttribute('href'))).toEqual(
      ['code', 'tests', 'tests', 'delivery', 'cost', 'activity'].map(pane => `#/tasks/AGT-7/${pane}`));

    const plain = new MouseEvent('click', { bubbles: true, cancelable: true });
    links[5].dispatchEvent(plain);
    expect([opened, plain.defaultPrevented]).toEqual([['activity'], true]);
    let kept: boolean | null = null;
    // The browser would open a second tab; the test only looks whether it may.
    fixture.nativeElement.addEventListener('click', (event: Event) => { kept = !event.defaultPrevented; event.preventDefault(); });
    links[0].dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ctrlKey: true }));
    expect([opened.length, kept]).toEqual([1, true]);
  });
});
