import { TestBed } from '@angular/core/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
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

  it('names the commits of the interface and the server only while a quick change makes them differ', async () => {
    const quick = '7c1d5e0aa1bb22cc33dd44ee55ff667788990011';
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT, interfaceCommit: quick }, []);
    trigger()!.click();
    await fixture.whenStable();
    expect(text(host, 'studio-live-commit')).toBe('Interface 7c1d5e0aa, server 2fe6b7949');
    for (const same of [null, undefined, COMMIT]) {
      fixture.componentRef.setInput('build', { version: '0.9.5', commit: COMMIT, interfaceCommit: same });
      await fixture.whenStable();
      expect(text(host, 'studio-live-commit')).toBe(COMMIT.slice(0, 12));
    }
  });

  const text = (host: HTMLElement, id: string) => host.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();
  const STOPPED = { project: 'demo', developState: 'running', lineStop: 'Legacy red receipt', lastGreenSha: null };
  const LAST_RED = { runId: 'red-run', tipSha: '66802627d0aabbccddeeff001122334455667788', finishedAtUtc: '2026-12-27T08:57:00Z',
    failedCommands: ['npm run test:unit', 'npm run test:ui', 'npm run test:chat'], failedCommandCount: 3 };

  it('names the failed command, the run and the effect of a line stop without its internal text', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT }, [{ ...STOPPED, lastRed: LAST_RED }]);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5 · Last full run failed');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('danger');
    trigger()!.click();
    await fixture.whenStable();
    expect(text(host, 'board-develop-state')).toBe('Last full run failed');
    expect(host.querySelector('[data-testid="board-develop-state"]')?.getAttribute('data-tone')).toBe('danger');
    expect(text(host, 'studio-live-develop-failed')).toBe('Failed: npm run test:unit and 2 more');
    expect(text(host, 'studio-live-develop-run')).toMatch(/^Run of Dec 27, 2026, .+ on 66802627d0aa$/);
    expect(text(host, 'studio-live-develop-effect')).toBe('Blocks new releases until a full run is green.');
    expect(host.textContent).not.toContain('Legacy red receipt');
    expect(fixture.componentInstance.developDetail()).toContain('Legacy red receipt');
  });

  it('names a single failed command without a count', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT },
      [{ ...STOPPED, lastRed: { ...LAST_RED, failedCommands: ['npm run test:unit'], failedCommandCount: 1 } }]);
    trigger()!.click();
    await fixture.whenStable();
    expect(text(host, 'studio-live-develop-failed')).toBe('Failed: npm run test:unit');
  });

  it('keeps the label and the effect of a line stop without a red run', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT }, [{ ...STOPPED, lastRed: null }]);
    trigger()!.click();
    await fixture.whenStable();
    expect(text(host, 'board-develop-state')).toBe('Last full run failed');
    expect(text(host, 'studio-live-develop-effect')).toBe('Blocks new releases until a full run is green.');
    expect(host.querySelector('[data-testid="studio-live-develop-failed"]')).toBeNull();
    expect(host.querySelector('[data-testid="studio-live-develop-run"]')).toBeNull();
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

  const UNVERIFIED = { project: 'demo', developState: 'inconclusive', lineStop: null,
    lastGreenSha: '8e942d64d731aec8a95568eea5f67f2616426fb4',
    pendingWindow: { tipSha: 'a441d473b2abab1d759de416146a045b3513441f', openedAtUtc: '2026-12-26T20:23:51+00:00',
      admissionReason: 'Waiting 00.11:22:08: coding slots 4/5 in use, above the post-merge share of 50%', starved: true } };

  it('says that develop is not verified and why the next full run waits, without alarming the button', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT }, [UNVERIFIED]);
    expect(trigger()?.textContent?.trim()).toBe('Live 0.9.5');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('success');
    trigger()!.click();
    await fixture.whenStable();
    expect(text(host, 'board-develop-state')).toBe('Develop not verified');
    expect(text(host, 'studio-live-develop')).toContain('Last green 8e942d64d731');
    expect(text(host, 'studio-live-develop-waits'))
      .toBe('Next full run: Waiting 00.11:22:08: coding slots 4/5 in use, above the post-merge share of 50%');
  });

  it('keeps the live button quiet for a red develop without a line stop', async () => {
    const { host } = await setup({ version: '0.9.5', commit: COMMIT }, [{ ...UNVERIFIED, developState: 'red', quarantinedCount: 1 }]);
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('success');
  });

  it('does not paint the button green when it names the unverified develop itself', async () => {
    const { host, trigger } = await setup(null, [UNVERIFIED]);
    expect(trigger()?.textContent?.trim()).toBe('Develop not verified');
    expect(host.querySelector('[data-testid="studio-live-state"]')?.getAttribute('data-tone')).toBe('neutral');
  });

  it('shows no waiting line while develop is green', async () => {
    const { fixture, host, trigger } = await setup({ version: '0.9.5', commit: COMMIT }, [{ ...UNVERIFIED, developState: 'green' }]);
    trigger()!.click();
    await fixture.whenStable();
    expect(host.querySelector('[data-testid="studio-live-develop-waits"]')).toBeNull();
  });

  it('closes the panel and releases its Escape entry when a refresh removes the button', async () => {
    const { fixture, host, trigger } = await setup(null, [UNVERIFIED]);
    const modalStack = TestBed.inject(ModalStackService);
    trigger()!.click();
    await fixture.whenStable();
    expect(modalStack.topId()).toBe('live-state');
    // A project change refreshes at once, like the 30 second poll.
    fixture.componentRef.setInput('project', 'other');
    fixture.detectChanges();
    TestBed.inject(HttpTestingController).expectOne('/api/develop-states').flush([UNVERIFIED]);
    await fixture.whenStable();
    expect(trigger()).toBeNull();
    expect(modalStack.depth()).toBe(0);
    fixture.componentRef.setInput('build', { version: '0.9.5', commit: COMMIT });
    await fixture.whenStable();
    expect(trigger()?.getAttribute('aria-expanded')).toBe('false');
    expect(host.querySelector('[data-testid="studio-live-panel"]')).toBeNull();
  });

  it('renders nothing without a live commit or a develop state', async () => {
    const { trigger } = await setup({ version: '0.9.5', commit: null }, []);
    expect(trigger()).toBeNull();
  });
});
