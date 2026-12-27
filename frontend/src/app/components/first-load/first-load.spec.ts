import { ChangeDetectionStrategy, Component, provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { ReadStatus } from '../../utils/first-load';
import { FirstLoadComponent } from './first-load';

const retried = vi.fn();
const navigated = vi.fn();

@Component({
  imports: [FirstLoadComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  // eslint-disable-next-line @angular-eslint/component-max-inline-declarations -- The host exists only in this spec.
  template: `
    <a href="#/ready" (click)="navigated()"><app-first-load [read]="read" label="open cards"><b data-testid="figure">0</b></app-first-load></a>
    <app-first-load [read]="read" kind="line" label="card counts"><i data-testid="sentence">0 cards</i></app-first-load>
    <app-first-load [read]="read" kind="list" label="running cards"><p data-testid="empty">Nothing runs right now.</p></app-first-load>
  `,
})
class HostComponent {
  readonly read = new ReadStatus(retried);
  navigated(): boolean {
    navigated();
    return false;
  }
}

async function mount() {
  retried.mockClear();
  navigated.mockClear();
  TestBed.configureTestingModule({ imports: [HostComponent], providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(HostComponent);
  await fixture.whenStable();
  const root = fixture.nativeElement as HTMLElement;
  return { fixture, root, read: fixture.componentInstance.read,
    count: (testid: string) => root.querySelectorAll(`[data-testid="${testid}"]`).length };
}

describe('FirstLoadComponent', () => {
  it('shows skeletons and neither a number nor an empty sentence before the first answer', async () => {
    const { root, count } = await mount();
    expect(count('first-load-skeleton')).toBe(3);
    expect(root.textContent).not.toContain('0');
    expect(root.textContent).not.toContain('Nothing runs');
    expect(root.querySelector('[aria-label="Loading open cards"]')).not.toBeNull();
  });

  it('shows the answer, also when it is zero', async () => {
    const { fixture, root, read, count } = await mount();
    read.succeed();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="figure"]')?.textContent).toBe('0');
    expect(root.querySelector('[data-testid="empty"]')).not.toBeNull();
    expect(count('first-load-skeleton') + count('first-load-stale') + count('first-load-failed')).toBe(0);
  });

  it('says "Not available" after a first failure and retries without following the tile link', async () => {
    const { fixture, root, read, count } = await mount();
    read.fail();
    await fixture.whenStable();
    expect(count('first-load-failed')).toBe(3);
    expect(root.textContent).not.toContain('0');
    // A line repeats figures of the page and leaves the retry to them.
    expect(count('first-load-retry')).toBe(2);
    root.querySelector<HTMLButtonElement>('a [data-testid="first-load-retry"]')!.click();
    expect(retried).toHaveBeenCalledOnce();
    expect(navigated).not.toHaveBeenCalled();
    await fixture.whenStable();
    expect(count('first-load-skeleton')).toBe(3);
  });

  it('keeps an earlier number with its time when a later read fails', async () => {
    const { fixture, root, read, count } = await mount();
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse('2026-12-27T05:12:00Z'));
    read.succeed();
    vi.restoreAllMocks();
    read.fail();
    await fixture.whenStable();
    expect(root.querySelector('[data-testid="figure"]')?.textContent).toBe('0');
    expect(root.querySelector('[data-testid="first-load-stale"]')?.textContent).toContain('As of 05:12 UTC');
    expect(count('first-load-stale')).toBe(2);
    expect(count('first-load-retry')).toBe(2);
  });
});
