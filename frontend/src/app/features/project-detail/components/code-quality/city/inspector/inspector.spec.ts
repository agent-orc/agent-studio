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
});
