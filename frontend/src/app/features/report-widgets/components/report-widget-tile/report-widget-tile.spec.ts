import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { RoundWidget } from '../../models/round-widget';
import { CHARTS, EDGE_CASES, notMeasured, widgetOf } from '../../testing/round-widgets.fixture';
import { ReportWidgetTileComponent } from './report-widget-tile';

function render(widget: RoundWidget) {
  const fixture = TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] }).createComponent(ReportWidgetTileComponent);
  fixture.componentRef.setInput('widget', widget);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const all = (selector: string) => [...host.querySelectorAll<HTMLElement>(selector)];
  return { fixture, host, all, marks: () => all('[data-chart-point]').map(mark => mark.getAttribute('aria-label')) };
}

describe('ReportWidgetTileComponent', () => {
  for (const chart of Object.values(CHARTS)) {
    it(`draws ${chart.form} small with its name and headline`, () => {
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
      it(`draws ${chart.form} small with ${name === 'one' ? 'one point' : name === 'zero' ? 'only zeros' : 'the largest values'}`, () => {
        const { host, marks } = render(widgetOf(chart));
        expect(marks().length).toBeGreaterThan(0);
        expect(host.innerHTML).not.toMatch(/NaN|Infinity|undefined/);
      });
    }
  }

  it('names the number under runs and grid', () => {
    expect(render(widgetOf(CHARTS.grid)).all('[data-testid=report-widget-caption]')[0].textContent).toBe('250 tests, 5 unstable');
  });

  it('names the number under runs without a caption from the server', () => {
    expect(render(widgetOf(CHARTS.runs)).all('[data-testid=report-widget-caption]')[0].textContent).toBe('6 of 42 runs red');
  });

  it('shows the headline alone when the widget has no chart or no values', () => {
    const { host } = render(widgetOf({ form: 'bars', unit: 'h', rows: [] }));
    expect(host.textContent).toContain('31 h');
    expect(host.querySelector('app-report-chart')).toBeNull();
  });

  it('shows the first deadline only', () => {
    expect(render(widgetOf(CHARTS.deadlines)).marks()).toHaveLength(1);
  });
});
