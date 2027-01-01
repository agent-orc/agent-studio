import { TestBed } from '@angular/core/testing';
import { answerQuestions } from '../questions';
import { InspectorComponent } from './inspector';
import { file } from '../fixture';

describe('City inspector', () => {
  it('starts with eight, caps the expansion at sixty and selects a path', () => {
    const rows = Array.from({ length: 61 }, (_, i) =>
      file({ path: i + '.cs', changes: i, repairs: 2 }),
    );
    const reports = answerQuestions(rows, { baseCommit: null, baseLabel: null }, []);
    const component = TestBed.createComponent(InspectorComponent);
    const report = reports[3];
    for (const [key, value] of Object.entries({
      report,
      reports,
      rows: report.rows,
      links: [],
      own: false,
    }))
      component.componentRef.setInput(key, value);
    const host: HTMLElement = component.nativeElement;
    component.detectChanges();
    expect(host.querySelectorAll('li')).toHaveLength(8);
    host.querySelector<HTMLButtonElement>('button.btn')!.click();
    component.detectChanges();
    expect(host.querySelectorAll('li')).toHaveLength(60);
    const choose = vi.fn();
    component.componentInstance.pickFile.subscribe(choose);
    host.querySelector<HTMLButtonElement>('button.file')!.click();
    expect(choose).toHaveBeenCalledWith('60.cs');
  });

  it('shows the full path of a file button in the shared tooltip on focus', () => {
    vi.useFakeTimers();
    const path = 'backend/Features/Orders/OrderHandler.cs';
    const reports = answerQuestions(
      [file({ path, changes: 9, repairs: 2 })],
      { baseCommit: null, baseLabel: null },
      [],
    );
    const component = TestBed.createComponent(InspectorComponent);
    try {
      const inputs = { report: reports[3], reports, rows: reports[3].rows, links: [], own: false };
      for (const [key, value] of Object.entries(inputs)) component.componentRef.setInput(key, value);
      component.detectChanges();
      const button = (component.nativeElement as HTMLElement).querySelector('button.file')!;
      expect(button.hasAttribute('title')).toBe(false);
      button.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
      vi.advanceTimersByTime(300);
      const hints = document.querySelectorAll('[role="tooltip"]');
      expect(Array.from(hints, (hint) => hint.textContent)).toEqual([path]);
      expect(button.getAttribute('aria-describedby')).toBe(hints[0].id);
    } finally {
      component.destroy();
      vi.useRealTimers();
    }
  });
});
