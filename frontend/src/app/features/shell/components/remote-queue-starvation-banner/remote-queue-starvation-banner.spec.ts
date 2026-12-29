import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { describe, expect, it } from 'vitest';
import { RemoteQueueStarvationBannerComponent } from './remote-queue-starvation-banner';

describe('RemoteQueueStarvationBannerComponent', () => {
  it('names a provider limit instead of reporting queue starvation', async () => {
    await TestBed.configureTestingModule({
      imports: [RemoteQueueStarvationBannerComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RemoteQueueStarvationBannerComponent);
    fixture.componentRef.setInput('projects', ['Demo']);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/runner/queue-starvation').flush({
      active: true,
      signal: 'limited',
      waitingTaskCount: 1,
      availableSlots: 4,
      thresholdMinutes: 30,
      claimProgressStalled: true,
      lastSuccessfulClaimAt: null,
      hasRejections: false,
      oldestEnteredLaneAt: null,
      observedAt: '2026-08-24T00:00:00Z',
      items: [],
      providerLimits: [{
        cliType: 'claude',
        observedAt: '2026-08-23T22:00:00Z',
        limitedUntil: '2026-08-24T00:20:00Z',
        reason: 'claude: limited until reset',
        resetTimeReported: true,
      }],
      pickupPauses: [],
    });
    fixture.detectChanges();

    const banner = fixture.nativeElement.querySelector(
      '[data-testid="remote-queue-starvation-banner"]',
    ) as HTMLElement;
    expect(banner.textContent).toContain('Claude claims limited until');
    expect(banner.textContent).toContain('resume automatically');
    expect(banner.textContent).toContain('Codex and other CLI claims remain eligible');
    expect(banner.textContent).not.toContain('waiting despite free Runner capacity');
    fixture.destroy();
    http.verify();
  });

  it('shows the reason for an infrastructure-breaker pickup pause', async () => {
    await TestBed.configureTestingModule({
      imports: [RemoteQueueStarvationBannerComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RemoteQueueStarvationBannerComponent);
    fixture.componentRef.setInput('projects', ['Demo']);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/runner/queue-starvation').flush({
      active: true,
      signal: 'paused',
      waitingTaskCount: 0,
      availableSlots: 0,
      thresholdMinutes: 30,
      claimProgressStalled: false,
      lastSuccessfulClaimAt: null,
      hasRejections: false,
      oldestEnteredLaneAt: null,
      observedAt: '2026-08-24T00:00:00Z',
      items: [],
      providerLimits: [],
      pickupPauses: [{
        projectName: 'Demo',
        reason: 'pickup paused: infra breaker, 3 failures cliType=claude at 2026-08-23T22:10:00Z',
        pausedAt: '2026-08-23T22:10:00Z',
        autoResumeAt: null,
      }],
    });
    fixture.detectChanges();

    const banner = fixture.nativeElement.querySelector(
      '[data-testid="remote-queue-starvation-banner"]',
    ) as HTMLElement;
    expect(banner.textContent).toContain('Pickup paused: infra breaker');
    expect(banner.textContent).toContain('3 failures cliType=claude');
    expect(banner.textContent).toContain('requires an operator resume');
    fixture.destroy();
    http.verify();
  });

  it('describes stalled claim progress without inventing a rejection', async () => {
    await TestBed.configureTestingModule({
      imports: [RemoteQueueStarvationBannerComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RemoteQueueStarvationBannerComponent);
    fixture.componentRef.setInput('projects', ['Demo']);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/runner/queue-starvation').flush({
      active: true,
      waitingTaskCount: 2,
      availableSlots: 8,
      thresholdMinutes: 30,
      claimProgressStalled: true,
      lastSuccessfulClaimAt: '2026-08-08T09:29:00Z',
      hasRejections: false,
      oldestEnteredLaneAt: '2026-08-08T09:00:00Z',
      observedAt: '2026-08-08T10:00:00Z',
      items: [
        { taskKey: 'AGT-1', taskId: 'one', projectName: 'Demo', title: 'One', enteredLaneAt: '2026-08-08T09:00:00Z' },
        { taskKey: 'OTH-1', taskId: 'other', projectName: 'Other', title: 'Other', enteredLaneAt: '2026-08-08T09:00:00Z' },
      ],
    });
    fixture.detectChanges();

    const banner = fixture.nativeElement.querySelector(
      '[data-testid="remote-queue-starvation-banner"]',
    ) as HTMLElement;
    expect(banner.textContent).toContain('1 task is waiting despite free Runner capacity');
    expect(banner.textContent).toContain('8 slots are available');
    expect(banner.textContent).toContain('No successful claim has been recorded for at least 30 minutes');
    expect(banner.textContent).not.toContain('rejection');
    fixture.destroy();
    http.verify();
  });

  it('shows the build-profile gate as the primary starvation reason', async () => {
    await TestBed.configureTestingModule({
      imports: [RemoteQueueStarvationBannerComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    const fixture = TestBed.createComponent(RemoteQueueStarvationBannerComponent);
    fixture.componentRef.setInput('projects', ['Quality Studio']);
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/runner/queue-starvation').flush({
      active: true,
      waitingTaskCount: 25,
      availableSlots: 4,
      thresholdMinutes: 30,
      claimProgressStalled: false,
      lastSuccessfulClaimAt: '2026-08-23T08:00:00Z',
      hasRejections: true,
      buildProfileGateBlockedTaskCount: 25,
      oldestEnteredLaneAt: '2026-08-18T08:00:00Z',
      observedAt: '2026-08-23T08:01:00Z',
      items: Array.from({ length: 25 }, (_, index) => ({
        taskKey: `QS-${index + 1}`,
        taskId: `quality-${index + 1}`,
        projectName: 'Quality Studio',
        title: `Quality task ${index + 1}`,
        enteredLaneAt: '2026-08-18T08:00:00Z',
        blockReasonCode: 'build-profile-gate',
        blockReason: 'build profile revalidation pending; grace runs exhausted',
      })),
    });
    fixture.detectChanges();

    const banner = fixture.nativeElement.querySelector(
      '[data-testid="remote-queue-starvation-banner"]',
    ) as HTMLElement;
    expect(banner.textContent).toContain('25 ready cards not claimable: build profile not validated');
    expect(banner.textContent).toContain('Revalidate the project build profile');
    expect(banner.textContent).toContain('4 Runner slots are available');
    fixture.destroy();
    http.verify();
  });

  describe('waiting reasons', () => {
    const SIGN_IN_BUSY = {
      code: 'codex-sign-in-busy', runnerId: 'agent-runner-01', runnerName: 'agent-runner-01',
      reason: 'All places for Codex sign-ins on the connected hosts are in use.',
    };
    // The live response of 2026-12-29 11:20 UTC, shortened as in the card.
    const LIVE = {
      active: true, waitingTaskCount: 1, availableSlots: 9, hasRejections: true, signal: 'stalled',
      items: [{
        taskKey: 'AGT-5530', projectName: 'Agent Studio',
        lastRejection: {
          code: 'host-model-unavailable', runnerName: 'kori-coding',
          reason: 'Host model unavailable on kori-coding: model-acceptance:codex:gpt-6.3-astra. Repair the host login or model access.',
          capability: 'model-acceptance:codex:gpt-6.3-astra',
        },
        blockReasonCode: null, blockReason: null, waitsBehind: [],
      }],
    };

    function items(first: number, count: number, lastRejection: unknown = null, projectName = 'Agent Studio') {
      return Array.from({ length: count }, (_, index) => ({
        taskKey: `AGT-${first + index}`, taskId: `task-${first + index}`, projectName, title: 'Task',
        enteredLaneAt: '2026-12-29T09:00:00Z', lastRejection, blockReasonCode: null, blockReason: null, waitsBehind: [],
      }));
    }

    async function render(snapshot: Record<string, unknown>, projects = ['Agent Studio']) {
      await TestBed.configureTestingModule({
        imports: [RemoteQueueStarvationBannerComponent],
        providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
      }).compileComponents();
      const fixture = TestBed.createComponent(RemoteQueueStarvationBannerComponent);
      fixture.componentRef.setInput('projects', projects);
      fixture.detectChanges();
      TestBed.inject(HttpTestingController).expectOne('/api/runner/queue-starvation').flush({
        active: true, availableSlots: 9, thresholdMinutes: 30, claimProgressStalled: false, ...snapshot,
      });
      fixture.detectChanges();
      const banner = (fixture.nativeElement as HTMLElement)
        .querySelector<HTMLElement>('[data-testid="remote-queue-starvation-banner"]')!;
      const text = (id: string) =>
        banner.querySelector(`[data-testid="${id}"]`)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
      const links = (id: string) => [...banner.querySelectorAll<HTMLAnchorElement>(`[data-testid="${id}"]`)]
        .map(link => [link.textContent?.trim(), link.getAttribute('href')]);
      const style = banner.classList.contains('notification--warning') ? 'warning'
        : banner.classList.contains('notification--info') ? 'calm' : 'other';
      return { fixture, banner, text, links, style };
    }

    it('names the missing model and keeps only the card link when the live response omits the runner id', async () => {
      const view = await render(LIVE);
      expect(view.text('notice-bar-headline')).toBe('1 task waits: no host offers the model gpt-6.3-astra.');
      expect(view.text('notice-bar-detail'))
        .toBe('Repair the sign-in or the model access of the host. AGT-5530');
      expect(view.style).toBe('warning');
      expect(view.links('queue-wait-place')).toEqual([]);
      expect(view.links('queue-wait-task')).toEqual([['AGT-5530', '#/tasks/AGT-5530']]);
      expect(view.text('notice-bar-other-groups')).toBeNull();
      expect(view.banner.textContent).not.toContain('despite free Runner capacity');
    });

    it('stays calm and links nothing while seven tasks wait for a free Codex sign-in', async () => {
      const view = await render({ items: items(1, 7, SIGN_IN_BUSY) });
      expect(view.text('notice-bar-headline')).toBe('7 tasks wait: all places for Codex sign-ins are in use.');
      expect(view.text('notice-bar-detail')).toBe('Work starts when a place opens. You do not have to do anything.');
      expect(view.style).toBe('calm');
      expect(view.banner.querySelectorAll('a')).toHaveLength(0);
    });

    it('leads with the largest group, names the other on a second line, and warns when either needs a person', async () => {
      const view = await render({ items: [...LIVE.items, ...items(1, 4, SIGN_IN_BUSY)] });
      expect(view.text('notice-bar-headline')).toBe('4 tasks wait: all places for Codex sign-ins are in use.');
      expect(view.text('notice-bar-detail')).toBe('Work starts when a place opens.');
      expect(view.text('notice-bar-other-groups')).toBe('Also waiting: 1 task, no host offers the model gpt-6.3-astra. '
        + 'Repair the sign-in or the model access of the host. AGT-5530');
      expect(view.style).toBe('warning');
      expect(view.links('queue-wait-place')).toHaveLength(0);
    });

    it('shows the server text of an unknown code', async () => {
      const view = await render({ items: items(1, 1, {
        code: 'brand-new-code', runnerId: 'r-7', runnerName: 'Runner 7', reason: 'The moon is in the way.',
      }) });
      expect(view.text('notice-bar-headline')).toBe('1 task cannot start.');
      expect(view.text('notice-bar-detail')).toBe('The moon is in the way. AGT-1 Open host Runner 7');
      expect(view.style).toBe('warning');
      expect(view.links('queue-wait-place')).toEqual([['Open host Runner 7', '#/workspace/settings/environment?host=r-7']]);
    });

    it('shows both server reasons and their cards when an unknown code repeats', async () => {
      const view = await render({ items: [
        ...items(1, 1, { code: 'new-hold', reason: 'The workspace is locked.' }),
        ...items(2, 1, { code: 'new-hold', reason: 'The project is offline.' }),
      ] });
      expect(view.text('notice-bar-headline')).toBe('1 task cannot start.');
      expect(view.text('notice-bar-detail')).toBe('The project is offline. AGT-2');
      expect(view.text('notice-bar-other-groups')).toBe('Also waiting: 1 task. The workspace is locked. AGT-1');
      expect(view.style).toBe('warning');
    });

    it('keeps the free capacity words only for tasks without a reason', async () => {
      const view = await render({ items: items(1, 4), claimProgressStalled: true });
      expect(view.text('notice-bar-headline')).toBe('4 tasks are waiting despite free Runner capacity.');
      expect(view.text('notice-bar-detail'))
        .toBe('9 slots are available. No successful claim has been recorded for at least 30 minutes.');
      expect(view.style).toBe('warning');
      expect(view.banner.querySelectorAll('a')).toHaveLength(0);
    });

    it('applies the project filter to the groups and their numbers', async () => {
      const snapshot = { items: [...items(1, 5, SIGN_IN_BUSY, 'Other'), ...items(10, 2, SIGN_IN_BUSY), ...LIVE.items] };
      const view = await render(snapshot, ['agent studio']);
      expect(view.text('notice-bar-headline')).toBe('2 tasks wait: all places for Codex sign-ins are in use.');
      expect(view.links('queue-wait-task').map(([key]) => key)).toEqual(['AGT-10', 'AGT-11', 'AGT-5530']);
      view.fixture.componentRef.setInput('projects', ['Other']);
      view.fixture.detectChanges();
      expect(view.text('notice-bar-headline')).toBe('5 tasks wait: all places for Codex sign-ins are in use.');
      expect(view.text('notice-bar-other-groups')).toBeNull();
    });

    it('opens a link without dropping the board filters', async () => {
      const before = window.location.hash;
      try {
        window.location.hash = '#/board&filters=tag%3Aui';
        const view = await render({ items: items(5530, 1, { ...LIVE.items[0].lastRejection, runnerId: 'host-7' }) });
        view.banner.querySelector<HTMLAnchorElement>('[data-testid="queue-wait-place"]')!.click();
        expect(window.location.hash).toBe('#/workspace/settings/environment?host=host-7&filters=tag%3Aui');
      } finally {
        window.location.hash = before;
      }
    });

    it('keeps the order, texts and style of the limit, pause and build profile branches', async () => {
      const limit = { cliType: 'claude', limitedUntil: 'soon', observedAt: '', reason: '', resetTimeReported: true };
      const pause = { projectName: 'Agent Studio', reason: 'infra breaker', pausedAt: null, autoResumeAt: null };
      const gated = items(20, 1).map(item => ({ ...item, blockReasonCode: 'build-profile-gate', blockReason: 'closed' }));
      const all = [...items(1, 7, SIGN_IN_BUSY), ...gated];
      const view = await render({ items: all, providerLimits: [limit], pickupPauses: [pause] });
      const show = (snapshot: Record<string, unknown>) => {
        view.fixture.componentInstance.snapshot.set({ active: true, availableSlots: 9, ...snapshot } as never);
        view.fixture.detectChanges();
        expect(view.banner.classList).toContain('notification--warning');
        expect(view.text('notice-bar-other-groups')).toBeNull();
        return [view.text('notice-bar-headline'), view.text('notice-bar-detail')];
      };
      expect(show({ items: all, providerLimits: [limit], pickupPauses: [pause] })).toEqual([
        'Claude claims limited until soon.',
        'The account-level provider limit is waiting for its reset and will resume automatically after a fresh quota probe. Codex and other CLI claims remain eligible.',
      ]);
      expect(show({ items: all, pickupPauses: [pause] })).toEqual([
        'Pickup paused: infra breaker.',
        'Agent Studio: infra breaker This breaker requires an operator resume after the infrastructure recovers.',
      ]);
      expect(show({ items: all })).toEqual([
        '1 ready card not claimable: build profile not validated.',
        'Revalidate the project build profile. 9 Runner slots are available.',
      ]);
    });
  });
});
