import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { RoundWidget } from '../../models/round-widget';
import { CHARTS, EDGE_CASES, notMeasured, widgetOf } from '../../testing/round-widgets.fixture';
import { ReportWidgetCardComponent } from './report-widget-card';

function render(widget: RoundWidget) {
  const fixture = TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] }).createComponent(ReportWidgetCardComponent);
  fixture.componentRef.setInput('widget', widget);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const all = (selector: string) => [...host.querySelectorAll<HTMLElement>(selector)];
  return { fixture, host, all, marks: () => all('[data-chart-point]').map(mark => mark.getAttribute('aria-label')) };
}

describe('ReportWidgetCardComponent', () => {
  for (const chart of Object.values(CHARTS)) {
    it(`draws ${chart.form} large with its name and headline`, () => {
      const widget = widgetOf(chart);
      const { host, marks } = render(widget);
      const drawn = host.querySelector('app-report-chart')!;
      expect(drawn.getAttribute('aria-label')).toBe(`${widget.name}: ${widget.headline.value} ${widget.headline.words}, ${widget.headline.compare}`);
      expect(drawn.querySelector(`app-${chart.form}-chart`)).not.toBeNull();
      expect(marks().length).toBeGreaterThan(0);
      expect(marks().every(Boolean)).toBe(true);
    });

    it(`says that ${chart.form} is not measured, with the reason and without a chart`, () => {
      const { host } = render(notMeasured(chart));
      expect(host.textContent).toContain('Not measured');
      expect(host.textContent).toContain('The nightly run has not finished.');
      expect(host.querySelector('app-report-chart')).toBeNull();
    });
  }

  for (const [name, charts] of Object.entries(EDGE_CASES)) {
    for (const chart of charts) {
      it(`draws ${chart.form} large with ${name === 'one' ? 'one point' : name === 'zero' ? 'only zeros' : 'the largest values'}`, () => {
        const { host, marks } = render(widgetOf(chart));
        expect(marks().length).toBeGreaterThan(0);
        expect(host.innerHTML).not.toMatch(/NaN|Infinity|undefined/);
      });
    }
  }

  it('switches to a table with the values of the chart and back', () => {
    const { fixture, host, all, marks } = render(widgetOf(CHARTS.bars));
    const button = host.querySelector('button')!;
    const drawn = marks();
    expect(button.textContent).toBe('Table');
    button.click();
    fixture.detectChanges();
    expect(button.textContent).toBe('Chart');
    expect(host.querySelector('app-report-chart')).toBeNull();
    expect(all('tr').map(row => [...row.children].map(cell => cell.textContent).join(', '))).toEqual(drawn);
    fixture.componentRef.setInput('widget', widgetOf(CHARTS.bars, { asOfUtc: '2026-12-28T09:00:00Z' }));
    fixture.detectChanges();
    expect(host.querySelector('table')).not.toBeNull();
    button.click();
    fixture.detectChanges();
    expect(marks()).toEqual(drawn);
  });

  it('links the source and closes the sentence once', () => {
    const { host } = render(widgetOf(CHARTS.grid, { sentence: 'Two tests are calm again.' }));
    expect(host.querySelector('p')!.textContent).toBe('Two tests are calm again. Source: Board');
    expect(host.querySelector('a')!.getAttribute('href')).toContain('/projects/example/board');
  });

  it('marks red runs with a sign', () => {
    const { all } = render(widgetOf(CHARTS.runs));
    expect(all('.red')).toHaveLength(6);
    expect(all('.red').every(run => run.textContent === '×')).toBe(true);
  });

  it('is one tab stop and moves between the values with the keyboard', () => {
    const { fixture, host, all } = render(widgetOf(CHARTS.columns));
    document.body.append(host);
    const stops = () => all('[data-chart-point]').map(mark => mark.tabIndex);
    const press = (key: string) => {
      (document.activeElement ?? host).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }));
      fixture.detectChanges();
    };
    all('[data-chart-point]')[0].focus();
    expect(document.querySelector('[role=tooltip]')?.textContent).toBe('16\n9 cards\nBefore');
    press('End');
    expect(stops()).toEqual([-1, -1, -1, -1, -1, -1, -1, -1, 0]);
    press('ArrowRight');
    press('ArrowLeft');
    expect(document.activeElement?.getAttribute('aria-label')).toBe('23, 13 cards, This week');
    fixture.destroy();
    expect(document.querySelector('[role=tooltip]')).toBeNull();
  });
});
