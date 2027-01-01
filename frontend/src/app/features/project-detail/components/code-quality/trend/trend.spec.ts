import { TestBed } from '@angular/core/testing';
import fixture from '../../../../../../../../testdata/code-quality.json';
import { TrendComponent } from './trend';

describe('Trend', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('retains the focused date when a backfill inserts a bucket and handles its later expiry', () => {
    const component = TestBed.createComponent(TrendComponent);
    const latest = fixture.latest.trend[0];
    const older = { ...latest, bucketStart: '2026-05-27', commit: 'a'.repeat(40) };
    const legacy = { ...older, bucketStart: '2026-05-22', commit: null };
    const update = (trend: (typeof legacy | typeof latest)[]) => {
      component.componentRef.setInput('data', { ...fixture.latest, trend });
      component.detectChanges();
    };
    update([older, latest]);
    const host: HTMLElement = component.nativeElement;
    const target = () =>
      host.querySelector<HTMLButtonElement>('[data-testid="trend-state-2026-05-27"]')!;
    const commits = () =>
      Array.from(host.querySelectorAll('[data-testid="trend-commit"]'), (node) =>
        node.textContent?.trim(),
      );
    const point = target();
    point.focus();
    update([legacy, older, latest]);
    expect(target()).toBe(point);
    expect(commits()).toEqual(Array(6).fill('aaaaaaaaa'));
    host.querySelector<HTMLButtonElement>('[data-testid="trend-state-2026-05-22"]')!.click();
    component.detectChanges();
    expect(commits()).toEqual(Array(6).fill('Commit unavailable'));
    update([older, latest]);
    expect(commits()).toEqual(Array(6).fill(latest.commit.slice(0, 9)));
  });
});
