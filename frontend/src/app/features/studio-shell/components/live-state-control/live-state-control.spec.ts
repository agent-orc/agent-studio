import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { UpdateClientService } from '../../../../services/update.service';
import { LiveStateControlComponent, type LiveBuild } from './live-state-control';

const COMMIT = '2fe6b7949aa0bb11cc22dd33ee44ff5566778899';

describe('LiveStateControlComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  async function setup(build: LiveBuild | null, develop: object[], updateCenter: { enabled: boolean; productVersion?: string } = { enabled: false }) {
    const centerOpen = signal(false);
    const update = { enabled: updateCenter.enabled, productVersion: signal(updateCenter.productVersion ?? ''),
      headLocal: signal('2fe6b79'), behindBy: signal(0), centerOpen, openCenter: vi.fn(() => centerOpen.set(true)) };
    await TestBed.configureTestingModule({
      imports: [LiveStateControlComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: UpdateClientService, useValue: update }],
    }).compileComponents();
    const fixture = TestBed.createComponent(LiveStateControlComponent);
    fixture.componentRef.setInput('build', build);
    fixture.componentRef.setInput('project', 'demo');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/develop-states').flush(develop);
    await fixture.whenStable();
    const host = fixture.nativeElement as HTMLElement;
    const trigger = () => host.querySelector<HTMLButtonElement>('[data-testid="studio-live-deploy"]');
    return { fixture, host, trigger, update };
  }

  it('names only the live version while develop is green and opens a panel with version, commit and develop', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT, deployedAt: '2026-12-27T08:30:00Z' },
      [{ project: 'demo', developState: 'green', lastGreenSha: COMMIT }]);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('success');
    expect(trigger()?.getAttribute('aria-expanded')).toBe('false');

    trigger()!.click();
    await fixture.whenStable();
    expect(trigger()?.getAttribute('aria-expanded')).toBe('true');
    expect(host.querySelector('[data-testid="studio-live-version"]')?.textContent?.trim()).toBe('0.9.5');
    expect(host.querySelector('[data-testid="studio-live-commit"]')?.textContent?.trim()).toBe(COMMIT.slice(0, 12));
    expect(host.querySelector('[data-testid="studio-live-switched"]')?.textContent).toContain('Dec 27, 2026');
    expect(host.querySelector('[data-testid="board-develop-state"]')?.textContent?.trim()).toBe('Develop green');
    expect(host.querySelector('[data-testid="studio-live-update-center"]')).toBeNull();
  });

  it('says Develop stopped on the button and keeps the reason in the panel', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT },
      [{ project: 'demo', developState: 'running', lineStop: 'Base suite failed twice', lastGreenSha: null }]);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5 · Develop stopped');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('danger');
    trigger()!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="board-develop-state"]')?.textContent?.trim())
      .toBe('Develop stopped · Base suite failed twice');
  });

  it('says Version differs when the Update Center expects another version and keeps its entry in the panel', async () => {
    const { fixture, host, trigger, update } = await setup({ version: '0.9.5', commit: COMMIT },
      [{ project: 'demo', developState: 'green', lastGreenSha: COMMIT }], { enabled: true, productVersion: '0.9.6' });
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5 · Version differs');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('warning');
    trigger()!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="studio-live-expected"]')?.textContent?.trim()).toBe('0.9.6');
    host.querySelector<HTMLButtonElement>('[data-testid="version-badge"]')!.click();
    await fixture.whenStable();
    expect(update.openCenter).toHaveBeenCalled();
    expect(host.querySelector('[data-testid="studio-live-panel"]')).toBeNull();
  });

  it('names a tag that differs from the running version', async () => {
    const { trigger } = await setup({ version: '0.9.5', commit: COMMIT, tag: 'v0.9.4' }, []);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5 · Version differs');
  });

  it('opens Delivery from the panel and closes on Escape with focus back on the button', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT, tag: 'v0.9.5' }, []);
    const delivery = vi.fn();
    fixture.componentInstance.deliveryRequested.subscribe(delivery);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5');
    trigger()!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="studio-live-develop"]')?.textContent?.trim()).toBe('Not reported');
    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="studio-live-panel"]')).toBeNull();
    expect(document.activeElement).toBe(trigger());
    trigger()!.click();
    await fixture.whenStable();
    host.querySelector<HTMLButtonElement>('[data-testid="studio-live-open-delivery"]')!.click();
    expect(delivery).toHaveBeenCalledTimes(1);
  });

  it('renders nothing without a live commit or a develop state', async () => {
    const { trigger } = await setup({ version: '0.9.5', commit: null }, []);
    expect(trigger()).toBeNull();
  });
});
