import { credentialFreeRepositoryUrl } from './first-run-checklist.models';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { FirstRunChecklistComponent } from './first-run-checklist.component';
import { AuthService } from '../../../../services/auth.service';
import type { AuthStatus } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';
import type { TaskDetail } from '../../../../models/task.model';
import { WorkspaceManagerService } from '../../state/workspace-manager.service';
import { WorkspaceOverlaysService } from '../../state/workspace-overlays.service';
import { RemoteHostsService } from '../../../remote-hosts/services/remote-hosts.service';
import { ProviderAuthStatusService } from '../../../remote-hosts/services/provider-auth-status.service';
import { CodexSignInDialogService } from '../../../remote-hosts/services/codex-sign-in-dialog.service';
import { ClaudeSignInDialogService } from '../../../remote-hosts/services/claude-sign-in-dialog.service';
import type { RemoteHost, RemoteHostCapabilityHealth } from '../../../remote-hosts/models/remote-host.model';
import type { ProviderAuthBadge } from '../../../remote-hosts/models/provider-auth.model';
import { of, throwError } from 'rxjs';
import { ServerCheckoutStore } from '../../../server-checkout';

describe('first-run repository URL', () => {
  it('accepts a credential-free clone URL', () => {
    expect(credentialFreeRepositoryUrl('https://github.com/example/demo.git')).toBe(true);
    expect(credentialFreeRepositoryUrl('ssh://git@github.com/example/demo.git')).toBe(true);
    expect(credentialFreeRepositoryUrl('git@github.com:example/demo.git')).toBe(true);
  });

  it.each([
    'https://owner:secret@github.com/example/demo.git',
    'https://github.com/example/demo.git?token=secret',
    'https://github.com/example/demo.git#secret',
    'ssh://owner@github.com/example/demo.git',
    'git@github.com:example/../demo.git',
    'file:///tmp/demo',
    'https://github.com/',
  ])('rejects unsafe URL %s', url => {
    expect(credentialFreeRepositoryUrl(url)).toBe(false);
  });
});

describe('FirstRunChecklistComponent probes', () => {
  const host = signal<RemoteHost[]>([]);
  const badges = signal<ProviderAuthBadge[]>([]);
  const authStatus = signal<AuthStatus | null>(null);
  const serverCheckout = { load: vi.fn(), start: vi.fn(), projectFor: vi.fn(() => null), viewFor: vi.fn(() => null) };
  const deviceLogins = { startDeviceLogin: vi.fn(), deviceLoginStatus: vi.fn(), cancelActiveDeviceLogin: vi.fn(),
    submitDeviceLoginCode: vi.fn() };
  let http: HttpTestingController;
  const readyBadge = (): ProviderAuthBadge => ({
    id: 'auth-a', provider: 'codex', providerLabel: 'Codex', runnerId: 'runner-a',
    hostId: 'runner-a', hostName: 'Runner A', aliases: ['runner-a'], state: 'ok',
    signal: 'healthy', detail: '', advertisedAt: new Date().toISOString(),
    lastSeenAt: new Date().toISOString(), consecutiveFailures: 0, reachable: true,
    expiresAt: null, expiresSoon: false, expiryLabel: null, limitedUntil: null,
    history: [],
  });
  const codexExecution = (): RemoteHostCapabilityHealth => ({
    key: 'cli-execution:codex', category: 'cli-execution', advertisedStatus: 'ready',
    healthState: 'healthy', isFresh: true, advertisedAt: new Date().toISOString(),
    freshUntil: new Date(Date.now() + 300_000).toISOString(), consecutiveFailures: 0,
    affectedClaims: [], recoveryHistory: [],
  });
  const codexReadiness = (readyUntil: string | null = codexExecution().freshUntil,
    refusal: string | null = null) => [{ provider: 'codex', readyUntil, refusal }];
  const onlineHost = (id: string, overrides: Partial<RemoteHost> = {}): RemoteHost => ({
    id, clientId: id, name: id, role: 'remote', address: null, status: 'online', os: 'Linux',
    lastHeartbeatAt: new Date().toISOString(), uptimeLabel: null, capabilities: [], cliQuotas: [], stats: null,
    ...overrides,
  });

  beforeEach(() => {
    for (const mock of Object.values(deviceLogins)) mock.mockReset();
    serverCheckout.load.mockReset();
    localStorage.removeItem('studio-first-run-proof');
    localStorage.removeItem('studio-first-run-git-setup-id');
    host.set([]);
    badges.set([]);
    authStatus.set({ authenticated: true, profile: 'networked', bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner',
        projects: [], disabled: false, mustChangePassword: false } });
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthService, useValue: { status: authStatus } },
      { provide: TaskService, useValue: {
        createJob: vi.fn(() => of({ id: 'proof-local' })),
        getDetail: vi.fn(() => of({ info: { state: '2-ready' } })),
      } },
      { provide: WorkspaceManagerService, useValue: {} },
      { provide: WorkspaceOverlaysService, useValue: { select: vi.fn() } },
      { provide: RemoteHostsService, useValue: { hosts: host, reload: vi.fn() } },
      { provide: ProviderAuthStatusService, useValue: { statuses: badges, refresh: vi.fn(), ...deviceLogins } },
      { provide: CodexSignInDialogService, useValue: {} },
      { provide: ClaudeSignInDialogService, useValue: {} },
      { provide: ServerCheckoutStore, useValue: serverCheckout },
    ] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  it('keeps owner, project, and Git pending when authority reads fail', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({}, { status: 503, statusText: 'Unavailable' });
    http.expectOne('/api/v1/projects').flush({}, { status: 503, statusText: 'Unavailable' });
    fixture.detectChanges();
    const component = fixture.componentInstance;
    expect(component.ownerReady()).toBe(false);
    expect(component.repositoryReady()).toBe(false);
    expect(component.gitReady()).toBe(false);
    fixture.destroy();
  });

  it('reads monolith owner enrollment from auth status when installation is absent', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({}, { status: 404, statusText: 'Not Found' });
    http.expectOne('/api/auth/status').flush(authStatus());
    http.expectOne('/api/v1/projects').flush({}, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    const banner = fixture.nativeElement.querySelector('[data-testid="first-run-task-server-unavailable"]') as HTMLElement;
    expect(banner.textContent).toContain('supports owner sign-in and second-factor enrollment');
    expect(banner.querySelector('a')?.getAttribute('href')).toContain('task-server-topology.md');
    expect(fixture.nativeElement.querySelector('[data-testid="first-run-owner"]')?.getAttribute('data-state')).toBe('ready');
    expect(fixture.componentInstance.ownerReady()).toBe(true);
    fixture.destroy();
  });

  it('keeps the monolith owner pending until auth status verifies enrollment and session', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({}, { status: 404, statusText: 'Not Found' });
    http.expectOne('/api/auth/status').flush({ ...authStatus(), authenticated: false });
    http.expectOne('/api/v1/projects').flush([]);
    fixture.detectChanges();
    expect(fixture.componentInstance.ownerReady()).toBe(false);
    expect(fixture.nativeElement.querySelector('[data-testid="first-run-owner"]')?.textContent)
      .not.toContain('Installation identity is unavailable');
    fixture.destroy();
  });

  it('requires an admitted fresh repository proof from a connected host', () => {
    host.set([onlineHost('runner-a', { pinnedCodingProviders: codexReadiness() })]);
    badges.set([readyBadge()]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ id: 'PROJ-1', workspaceId: 'ws-a', displayName: 'Demo',
      shortCode: 'DM', archived: false, storageLocation: '/tmp/demo' }]);
    http.expectOne('/api/v1/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git', integrationRef: 'main',
      releaseRef: null, deliveryPolicy: 'manual-publication',
    }, probes: [{ runnerId: 'runner-a', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    const component = fixture.componentInstance;
    expect(component.ownerReady()).toBe(true);
    expect(component.providersReady()).toBe(true);
    expect(component.gitReady()).toBe(true);
    fixture.detectChanges();
    const step = (id: string) => fixture.nativeElement.querySelector(
      `[data-testid="${id}"] [data-testid="first-run-step-state"]`) as HTMLElement;
    expect([step('first-run-git').dataset['tone'], step('first-run-git').dataset['icon'], step('first-run-git').textContent?.trim()])
      .toEqual(['success', 'check', 'Verified']);
    expect([step('first-run-proof').dataset['tone'], step('first-run-proof').textContent?.trim()]).toEqual(['neutral', 'Pending']);
    const provider = fixture.nativeElement.querySelector('[data-testid="first-run-provider-state"]') as HTMLElement;
    expect(provider.dataset['tone']).toBe('success');
    host.set([{ ...host()[0], status: 'offline' }]);
    expect(component.gitReady()).toBe(false);
    fixture.destroy();
  });

  it('admits a tool-only review and the working coding provider for this project', () => {
    const now = new Date().toISOString();
    host.set(['coding', 'review', 'spare'].map(id => onlineHost(id, {
      serviceRole: id === 'review' ? 'review' : 'coding', lastHeartbeatAt: now, capacityHostId: 'same-machine',
      capabilityHealth: id === 'spare' ? [codexExecution()] : [],
    })));
    badges.set(['codex', 'claude'].map(provider => ({ ...readyBadge(), id: provider, provider,
      runnerId: 'coding', aliases: ['coding', 'same-machine'], state: provider === 'codex' ? 'ok' : 'unavailable' })));
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'p', workspaceId: 'ws', name: 'Demo', taskKeyPrefix: 'DM' }]);
    http.expectOne('/api/v1/projects/p/repository').flush({
      registration: { projectId: 'p', deliveryPolicy: 'reviewed-publication' }, reviewProviders: [],
      probes: [{ runnerId: 'coding', admitted: true, verdict: 'admitted', observedAt: now },
        { runnerId: 'review', admitted: true, verdict: 'admitted-read', observedAt: now }],
    });
    const component = fixture.componentInstance;
    component.demoRepositoryConfirmed.set(true);
    expect(component.canStartProof()).toBe(false);
    expect(component.readiness().providerReasons).toEqual([
      'Coding (coding): Fresh Task Server provider readiness is required.',
    ]);
    const updateReadiness = (facts: ReturnType<typeof codexReadiness>) => host.update(hosts => hosts.map(runner =>
      runner.id === 'coding' ? { ...runner, pinnedCodingProviders: facts, capabilityHealth: [
        codexExecution(), { ...codexExecution(), key: 'provider-auth:codex', category: 'provider-auth' },
      ] } : runner));
    updateReadiness(codexReadiness(now));
    expect(component.canStartProof()).toBe(false);

    const reason = "Provider authorization for 'codex' is blocked on this host.";
    updateReadiness(codexReadiness(null, reason));
    fixture.detectChanges();
    const create: HTMLButtonElement = fixture.nativeElement.querySelector('[data-testid="first-run-create-proof"]');
    expect(create.disabled).toBe(true);
    expect(fixture.nativeElement.querySelector('[data-testid="first-run-providers"]').textContent).toContain(reason);

    updateReadiness(codexReadiness());
    fixture.detectChanges();
    expect(create.disabled).toBe(false);
    expect(component.canStartProof()).toBe(true);
    const repository = component.repository().value!;
    const [coding, review] = repository.probes;
    for (const [changed, reason] of [
      [{ ...review, observedAt: new Date(component.nowMs() - 600_000).toISOString() }, 'Review (review): Repository probe is stale.'],
      [{ ...review, admitted: false, verdict: 'origin-mismatch' }, 'Review (review): The observed remote differs'],
      [{ ...coding, admitted: false, verdict: 'push-failed' }, 'Coding (coding): Push to the registered origin'],
      [{ ...coding, verdict: 'admitted-read' }, 'Coding (coding): Push to the registered origin'],
    ] as const) {
      component.repository.set({ error: false, value: { ...repository,
        probes: repository.probes.map(probe => probe.runnerId === changed.runnerId ? changed : probe) } });
      fixture.detectChanges();
      expect(component.canStartProof(), reason).toBe(false);
      expect(fixture.nativeElement.querySelector('[data-testid="first-run-git"]').textContent).toContain(reason);
    }
    component.repository.set({ error: false, value: { ...repository, reviewProviders: ['codex'] } });
    expect(component.canStartProof()).toBe(false);
    expect(component.readiness().providerReasons.join(' ')).toContain('Review (review)');
    badges.update(all => [...all, { ...all[0], id: 'review:codex', runnerId: 'review' }]);
    expect(component.canStartProof()).toBe(true);
    fixture.destroy();
  });

  it('keeps the sample pending when an explicit placement capability expires between host refreshes', () => {
    vi.useFakeTimers();
    try {
      checkPlacementExpiry();
    } finally {
      vi.useRealTimers();
    }
  });

  function checkPlacementExpiry(): void {
    const freshUntil = new Date(Date.now() + 5_000).toISOString();
    host.set([onlineHost('runner-a', { pinnedCodingProviders: codexReadiness(), capabilityHealth: [
      codexExecution(),
      { ...codexExecution(), key: 'provider-auth:codex', category: 'provider-auth' },
      { ...codexExecution(), key: 'platform:linux', category: 'platform', freshUntil },
    ] })]);
    badges.set([readyBadge()]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'PROJ-1', workspaceId: 'ws-a',
      name: 'Demo', taskKeyPrefix: 'DM' }]);
    http.expectOne('/api/v1/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git', integrationRef: 'main',
      releaseRef: null, deliveryPolicy: 'manual-publication',
    }, codingPlacement: { requiredCapabilities: ['platform:linux'] },
    probes: [{ runnerId: 'runner-a', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    const component = fixture.componentInstance;
    component.demoRepositoryConfirmed.set(true);
    fixture.detectChanges();
    expect(component.canStartProof()).toBe(true);
    // No host refresh: the advertisement still says isFresh, but its window has passed.
    vi.advanceTimersByTime(5_000);
    fixture.detectChanges();
    expect(component.canStartProof()).toBe(false);
    expect(component.readiness().providerReasons).toEqual([
      'Coding (runner-a): Project placement requires platform:linux.',
    ]);
    fixture.destroy();
  }

  it('creates a proof card through the networked Task Server project route', () => {
    host.set([onlineHost('runner-a', { pinnedCodingProviders: codexReadiness() })]);
    badges.set([readyBadge()]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'PROJ-1', workspaceId: 'ws-a',
      name: 'Demo', taskKeyPrefix: 'DM' }]);
    http.expectOne('/api/v1/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git', integrationRef: 'main',
      releaseRef: null, deliveryPolicy: 'manual-publication',
    }, probes: [{ runnerId: 'runner-a', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    const component = fixture.componentInstance;
    component.demoRepositoryConfirmed.set(true);
    const refusal = "Provider authorization for 'codex' is blocked on this host.";
    host.update(([runner]) => [{ ...runner, pinnedCodingProviders: codexReadiness(null, refusal),
      providerAuthorizationVetoes: ['codex'] }]);
    expect(component.canStartProof()).toBe(false);
    expect(component.readiness().providerReasons).toEqual([
      `Coding (runner-a): ${refusal}`,
    ]);
    component.startProof();
    http.expectNone('/api/v1/projects/PROJ-1/tasks');
    host.update(([runner]) => [{ ...runner, pinnedCodingProviders: codexReadiness(),
      providerAuthorizationVetoes: ['claude'] }]);
    expect(component.canStartProof()).toBe(true);
    component.startProof();
    const request = http.expectOne('/api/v1/projects/PROJ-1/tasks');
    expect(request.request.body).toMatchObject({ state: '2-ready', cliType: 'codex' });
    request.flush({ taskId: 'proof-a' });
    http.expectOne('/api/v1/projects/PROJ-1/tasks/proof-a').flush({ taskId: 'proof-a', state: '2-ready' });
    http.expectOne('/api/v1/projects/PROJ-1/tasks/proof-a/attempts').flush([]);
    http.expectOne('/api/v1/integrations?taskId=proof-a').flush([]);
    expect(component.proof()?.id).toBe('proof-a');
    expect(component.proofRan()).toBe(false);
    expect(component.proofReviewed()).toBe(false);
    expect(component.proofIntegrated()).toBe(false);
    component.reload();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'PROJ-1', workspaceId: 'ws-a',
      name: 'Demo', taskKeyPrefix: 'DM' }]);
    http.expectOne('/api/v1/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git', integrationRef: 'main',
      releaseRef: null, deliveryPolicy: 'manual-publication',
    }, probes: [] });
    http.expectOne('/api/v1/projects/PROJ-1/tasks/proof-a').flush({ taskId: 'proof-a', state: '6-completed' });
    http.expectOne('/api/v1/projects/PROJ-1/tasks/proof-a/attempts').flush([{
      run: { resultSha: 'example-sha', finishedAt: new Date().toISOString() },
    }]);
    http.expectOne('/api/v1/integrations?taskId=proof-a').flush([{
      reviewAttemptId: 'review-a', status: 'integrated', integratedSha: 'example-sha',
    }]);
    expect(component.proofRan()).toBe(true);
    expect(component.proofReviewed()).toBe(true);
    expect(component.proofIntegrated()).toBe(true);
    fixture.destroy();
  });

  it('reads local owner, registry, and checkout proof from the local backend', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([{ id: 'PROJ-1', displayName: 'Demo',
      shortCode: 'DM', workspaceId: 'ws-a', archived: false, storageLocation: '/tmp/demo',
      repositoryPath: '/tmp/repo', repositoryUrl: 'https://github.com/example/demo.git' }]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [{ runnerId: 'local', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    const component = fixture.componentInstance;
    expect(component.ownerReady()).toBe(true);
    expect(component.repositoryReady()).toBe(true);
    expect(component.gitReady()).toBe(true);
    component.proofDetail.set({ info: { state: '4-auto-review',
      reviewProjection: { latestOutcome: 'Pass' },
      integration: { status: 'merged-locally', verification: {
        state: 'integrated-verified', sha: 'verified-integration-sha',
      } } } } as unknown as TaskDetail);
    expect(component.proofReviewed()).toBe(true);
    expect(component.proofIntegrated()).toBe(true);
    fixture.destroy();
  });

  it('tells the local profile that approval and host enrollment need the owner and offers to create it', () => {
    authStatus.set({ authenticated: false, profile: 'local', bootstrapRequired: true });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectNone('/api/v1/installation');
    http.expectOne('/api/projects').flush([]);
    // The owner account does not block the proof card; it gates approval and enrollment.
    expect(fixture.componentInstance.ownerReady()).toBe(true);
    const owner = fixture.nativeElement.querySelector('[data-testid="first-run-owner"]') as HTMLElement;
    expect(owner.dataset['state']).toBe('ready');
    expect(owner.textContent).not.toContain('No owner sign-in is needed');
    expect(owner.querySelector('[data-testid="first-run-owner-local"]')?.textContent)
      .toContain('production approval and run-host enrollment need the owner account');
    expect(owner.querySelector('[data-testid="local-owner-open"]')?.textContent).toContain('Create owner account');
    expect(owner.textContent).toContain('Needed for approval');

    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false,
      user: { id: 'owner', username: 'owner', displayName: 'Owner', role: 'owner', projects: [], disabled: false, mustChangePassword: false } });
    fixture.detectChanges();
    expect(owner.querySelector('[data-testid="local-owner-signed-in"]')?.textContent).toContain('Signed in as Owner');
    expect(owner.textContent).toContain('Signed in');
    fixture.destroy();
  });

  it('accepts a fresh ok provider probe on a degraded host and explains stale ok badges', () => {
    authStatus.set({ authenticated: false, profile: 'local', bootstrapRequired: true });
    host.set([{ id: 'runner-a', clientId: 'runner-a', status: 'degraded',
      lastHeartbeatAt: new Date().toISOString() } as RemoteHost]);
    badges.set([readyBadge()]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([]);
    const component = fixture.componentInstance;
    expect(component.activeHosts()).toHaveLength(1);
    expect(component.providersReady()).toBe(true);
    expect(component.selectedProvider()?.provider).toBe('codex');
    badges.set([{ ...readyBadge(), lastSeenAt: new Date(Date.now() - 6 * 60_000).toISOString() }]);
    fixture.detectChanges();
    expect(component.providersReady()).toBe(false);
    expect(fixture.nativeElement.querySelector('[data-testid="first-run-providers"]')?.textContent)
      .toContain('Provider probe is stale.');
    fixture.destroy();
  });

  it('keeps a registered local project pending until checkout is persisted', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([{ id: 'PROJ-1', displayName: 'Demo',
      shortCode: 'DM', workspaceId: 'ws-a', archived: false, storageLocation: '/tmp/demo' }]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [] });
    expect(fixture.componentInstance.repositoryReady()).toBe(false);
    expect(fixture.componentInstance.gitSetupValid()).toBe(true);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="first-run-git-setup"]')).not.toBeNull();
    fixture.destroy();
  });

  it('starts the local runner after creating the proof card', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    host.set([{ id: 'runner-a', clientId: 'runner-a', status: 'online',
      lastHeartbeatAt: new Date().toISOString() } as RemoteHost]);
    badges.set([readyBadge()]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([{ id: 'PROJ-1', displayName: 'Demo',
      shortCode: 'DM', workspaceId: 'ws-a', archived: false,
      storageLocation: '/tmp/demo', repositoryPath: '/tmp/repo' }]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [{ runnerId: 'local', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    const component = fixture.componentInstance;
    component.demoRepositoryConfirmed.set(true);
    expect(component.canStartProof()).toBe(true);
    component.startProof();
    http.expectOne('/api/runner/Demo/start').flush({});
    expect(component.proof()?.id).toBe('proof-local');
    fixture.destroy();
  });

  it('refreshes repository status after registration during an active probe', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    const project = { id: 'PROJ-1', displayName: 'Demo', shortCode: 'DM',
      workspaceId: 'ws-a', archived: false, storageLocation: '/tmp/demo',
      repositoryPath: '/tmp/repo' };
    const origin = 'https://github.com/example/demo.git';
    http.expectOne('/api/projects').flush([project]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({}, {
      status: 404, statusText: 'Pending',
    });
    const component = fixture.componentInstance;
    component.repositoryUrl.set(origin);
    component.reload();
    component.registerRepository();
    http.expectOne('/api/projects/PROJ-1').flush({});
    expect(component.repositoryReady()).toBe(false);
    http.expectOne('/api/projects').flush([project]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({}, {
      status: 404, statusText: 'Pending',
    });
    http.expectOne('/api/projects').flush([{ ...project, repositoryUrl: origin }]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({
      registration: { projectId: 'PROJ-1', repositoryUrl: origin,
        integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication' },
      probes: [],
    });
    expect(component.repositoryReady()).toBe(true);
    fixture.destroy();
  });

  it('hands a token to the selected runner once and verifies without rereading it', () => {
    host.set([{ id: 'runner-a', clientId: 'runner-a', name: 'Runner A', status: 'online',
      lastHeartbeatAt: new Date().toISOString() } as RemoteHost]);
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'PROJ-1', workspaceId: 'ws-a',
      name: 'Demo', taskKeyPrefix: 'DM' }]);
    http.expectOne('/api/v1/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [] });
    const component = fixture.componentInstance;
    component.gitRunnerId.set('runner-a');
    component.gitMethod.set('token');
    const token = 'test-' + 'x'.repeat(32);
    component.gitToken.set(token);
    component.startGitSetup();
    const start = http.expectOne('/api/v1/management/runner-git-setups');
    expect(start.request.body.token).toBe(token);
    start.flush({ id: 'git-a', runnerId: 'runner-a', repositoryUrl: 'https://github.com/example/demo.git',
      method: 'token', state: 'awaiting-verify', publicKey: null,
      fetchVerified: false, pushVerified: false });
    expect(component.gitToken()).toBe('');
    expect(JSON.stringify(component.gitSetup())).not.toContain(token);
    component.verifyGitSetup();
    http.expectOne('/api/v1/management/runner-git-setups/git-a/verify').flush(null, { status: 202,
      statusText: 'Accepted' });
    http.expectOne('/api/v1/management/runner-git-setups/git-a').flush({
      id: 'git-a', runnerId: 'runner-a', repositoryUrl: 'https://github.com/example/demo.git',
      method: 'token', state: 'verifying', publicKey: null,
      fetchVerified: false, pushVerified: false,
    });
    fixture.destroy();
  });

  it('issues a one-time review join token only for a valid HTTPS authority', async () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([]);
    const component = fixture.componentInstance;
    component.joinRole.set('review');
    component.joinServerUrl.set('https://studio.example.test');
    component.joinRunnerName.set('linux-a');
    expect(component.joinValid()).toBe(true);
    const issuance = component.generateJoinToken();
    const request = http.expectOne('/api/v1/management/host-join-tokens');
    expect(request.request.body.runnerName).toBe('linux-a');
    request.flush({ joinToken: 'aosj2-example', runnerId: 'linux-a', expiresAt: 'soon' });
    await issuance;
    expect(component.joinCommand()).toContain('--join-token-file ./join.token');
    fixture.destroy();
  });

  it('points the networked monolith to runner enrollment instead of the join form', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({}, { status: 404, statusText: 'Not Found' });
    http.expectOne('/api/auth/status').flush(authStatus());
    http.expectOne('/api/v1/projects').flush({}, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="first-run-join-host"]')).toBeNull();
    const pointer = root.querySelector('[data-testid="first-run-join-monolith"]') as HTMLElement;
    expect(pointer.textContent).toContain('New enrollment code');
    (root.querySelector('[data-testid="first-run-open-runner-enrollment"]') as HTMLButtonElement).click();
    expect(TestBed.inject(WorkspaceOverlaysService).select).toHaveBeenCalledWith('access');
    http.expectNone('/api/v1/management/host-join-tokens');
    fixture.destroy();
  });

  for (const [status, body, code] of [
    [400, { error: 'invalid-host-join-request' }, 'invalid-host-join-request'],
    [403, { code: 'owner-role-required', message: 'x' }, 'owner-role-required'],
    [409, { code: 'enrolment-conflict', message: 'x' }, 'enrolment-conflict'],
  ] as const) {
    it(`shows the standalone Task Server error code for ${status}`, async () => {
      const fixture = TestBed.createComponent(FirstRunChecklistComponent);
      fixture.detectChanges();
      http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
      http.expectOne('/api/v1/projects').flush([]);
      fixture.detectChanges();
      const root = fixture.nativeElement as HTMLElement;
      expect(root.querySelector('[data-testid="first-run-join-monolith"]')).toBeNull();
      expect(root.querySelector('[data-testid="first-run-join-host"]')).not.toBeNull();
      const component = fixture.componentInstance;
      component.joinServerUrl.set('https://studio.example.test');
      component.joinRunnerName.set('linux-a');
      component.joinRole.set('review');
      const issuance = component.generateJoinToken();
      http.expectOne('/api/v1/management/host-join-tokens').flush(body, { status, statusText: 'Error' });
      await issuance;
      expect(component.joinError()).toBe(`The join token could not be issued (${status}: ${code}).`);
      fixture.destroy();
    });
  }

  it('keeps the generic join message when the server gives no code', async () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([]);
    const component = fixture.componentInstance;
    component.joinServerUrl.set('https://studio.example.test');
    component.joinRunnerName.set('linux-a');
    component.joinRole.set('review');
    const issuance = component.generateJoinToken();
    http.expectOne('/api/v1/management/host-join-tokens').flush(null, { status: 500, statusText: 'Error' });
    await issuance;
    expect(component.joinError()).toContain('Check the host name and owner session.');
    fixture.destroy();
  });

  it('shows neither the join form nor the monolith pointer on the local profile', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([]);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('[data-testid="first-run-join-host"]')).toBeNull();
    expect(root.querySelector('[data-testid="first-run-join-monolith"]')).toBeNull();
    fixture.destroy();
  });

  it('starts local deploy-key setup through the local backend', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([{ id: 'PROJ-1', displayName: 'Demo',
      shortCode: 'DM', workspaceId: 'ws-a', archived: false, storageLocation: '/tmp/demo',
      repositoryPath: '/tmp/repo' }]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [] });
    const component = fixture.componentInstance;
    expect(component.gitSetupValid()).toBe(true);
    component.startGitSetup();
    const request = http.expectOne('/api/first-run/git-setups');
    expect(request.request.body).toEqual({ projectId: 'PROJ-1', method: 'deploy-key', token: null });
    request.flush({ id: 'local-git-a', state: 'awaiting-github', publicKey: 'ssh-ed25519 sample',
      fetchVerified: false, pushVerified: false });
    expect(component.gitSetup()?.publicKey).toBe('ssh-ed25519 sample');
    fixture.destroy();
  });

  it('verifies repository access for a second project chosen in the checklist (AGT-3809)', () => {
    authStatus.set({ authenticated: true, profile: 'local', bootstrapRequired: false });
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/projects').flush([
      { id: 'PROJ-1', displayName: 'Demo', shortCode: 'DM', workspaceId: 'ws-a', archived: false,
        storageLocation: '/tmp/demo', repositoryPath: '/tmp/repo', repositoryUrl: 'https://github.com/example/demo.git' },
      { id: 'PROJ-2', displayName: 'Library', shortCode: 'LIB', workspaceId: 'ws-a', archived: false,
        storageLocation: '/tmp/library', repositoryUrl: 'https://github.com/example/library.git' },
    ]);
    http.expectOne('/api/first-run/projects/PROJ-1/repository').flush({ registration: {
      projectId: 'PROJ-1', repositoryUrl: 'https://github.com/example/demo.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [{ runnerId: 'local', admitted: true, verdict: 'admitted', detail: null,
      observedAt: new Date().toISOString() }] });
    fixture.detectChanges();
    const select = fixture.nativeElement.querySelector('[data-testid="first-run-project-select"]') as HTMLSelectElement;
    expect([...select.options].map(option => option.textContent?.trim())).toEqual(['Demo', 'Library']);

    select.value = 'PROJ-2';
    select.dispatchEvent(new Event('change'));
    http.expectOne('/api/projects').flush([
      { id: 'PROJ-1', displayName: 'Demo', shortCode: 'DM', workspaceId: 'ws-a', archived: false,
        storageLocation: '/tmp/demo', repositoryPath: '/tmp/repo', repositoryUrl: 'https://github.com/example/demo.git' },
      { id: 'PROJ-2', displayName: 'Library', shortCode: 'LIB', workspaceId: 'ws-a', archived: false,
        storageLocation: '/tmp/library', repositoryUrl: 'https://github.com/example/library.git' },
    ]);
    http.expectOne('/api/first-run/projects/PROJ-2/repository').flush({ registration: {
      projectId: 'PROJ-2', repositoryUrl: 'https://github.com/example/library.git',
      integrationRef: 'main', releaseRef: null, deliveryPolicy: 'reviewed-publication',
    }, probes: [] });
    const component = fixture.componentInstance;
    expect(component.selectedProject()?.id).toBe('PROJ-2');
    expect(component.repositoryReady()).toBe(false);
    expect(serverCheckout.load).toHaveBeenLastCalledWith('PROJ-2');

    component.startGitSetup();
    const request = http.expectOne('/api/first-run/git-setups');
    expect(request.request.body).toEqual({ projectId: 'PROJ-2', method: 'deploy-key', token: null });
    request.flush({ id: 'local-git-b', state: 'awaiting-github', publicKey: 'ssh-ed25519 sample',
      fetchVerified: false, pushVerified: false });
    fixture.destroy();
  });

  it('signs in through the shared Task Server device-login service of the Access page', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([]);
    const session = { handle: 'dlogin_a', state: 'queued' as const, verificationUrl: null, userCode: null,
      sessionKey: 'key-a', expiresAt: new Date(Date.now() + 900_000).toISOString() };
    deviceLogins.startDeviceLogin.mockReturnValue(of(session));
    deviceLogins.deviceLoginStatus.mockReturnValue(of({ ...session, sessionKey: null, state: 'running',
      detail: null, verificationUrl: 'https://claude.ai/oauth/authorize' }));
    const component = fixture.componentInstance;
    component.signIn({ ...readyBadge(), provider: 'claude', providerLabel: 'Claude', hostId: 'host-a' });
    expect(deviceLogins.startDeviceLogin).toHaveBeenCalledWith('host-a', 'claude', 'runner-a');
    component.refreshDeviceLogin();
    expect(deviceLogins.deviceLoginStatus).toHaveBeenCalledWith('dlogin_a', 'key-a');
    component.refreshDeviceLogin();
    expect(deviceLogins.deviceLoginStatus).toHaveBeenNthCalledWith(2, 'dlogin_a', 'key-a');
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    expect(host.querySelector('[data-testid="first-run-device-login"]')?.textContent).toContain('Claude on Runner A: running');
    expect(host.querySelector<HTMLElement>('[data-testid="first-run-device-state"]')?.dataset['icon']).toBe('spinner');
    expect(host.querySelector('[data-testid="first-run-device-url"]')?.getAttribute('href'))
      .toBe('https://claude.ai/oauth/authorize');
    expect(host.querySelector('[data-testid="device-login-auth-code"]')).toBeNull();
    deviceLogins.deviceLoginStatus.mockReturnValue(of({ ...session, state: 'failed',
      detail: 'The sign-in timed out.' }));
    component.refreshDeviceLogin();
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('The sign-in timed out.');
    expect(host.querySelector('[data-testid="first-run-device-url"]')).toBeNull();
    fixture.destroy();
  });

  it('sends the pasted Claude authorization code once and keeps no copy of it', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([]);
    const session = { handle: 'dlogin_c', state: 'queued' as const, verificationUrl: null, userCode: null,
      sessionKey: 'key-c', expiresAt: new Date(Date.now() + 900_000).toISOString() };
    const awaiting = { ...session, sessionKey: null, state: 'running' as const, detail: null,
      verificationUrl: 'https://claude.com/cai/oauth/authorize?code=true', codeState: 'awaiting' as const };
    deviceLogins.startDeviceLogin.mockReturnValue(of(session));
    deviceLogins.deviceLoginStatus.mockReturnValue(of(awaiting));
    deviceLogins.submitDeviceLoginCode.mockReset();
    const component = fixture.componentInstance;
    component.signIn({ ...readyBadge(), provider: 'claude', providerLabel: 'Claude', hostId: 'host-a' });
    component.refreshDeviceLogin();
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const input = host.querySelector<HTMLInputElement>('[data-testid="device-login-auth-code"]')!;
    const submit = () => host.querySelector<HTMLButtonElement>('[data-testid="device-login-auth-code-submit"]')!;
    const type = (value: string) => {
      input.value = value;
      input.dispatchEvent(new Event('input'));
      fixture.detectChanges();
    };
    expect(input).not.toBeNull();
    expect(submit().disabled).toBe(true);

    deviceLogins.submitDeviceLoginCode.mockReturnValueOnce(throwError(() => ({
      error: { message: 'Paste the complete authorization code shown after the Claude sign-in.' } })));
    type('not a code');
    submit().click();
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent)
      .toContain('Paste the complete authorization code shown after the Claude sign-in.');

    deviceLogins.submitDeviceLoginCode.mockReturnValueOnce(of(undefined));
    type('  pasted-code#state  ');
    submit().click();
    fixture.detectChanges();
    expect(deviceLogins.submitDeviceLoginCode).toHaveBeenLastCalledWith('dlogin_c', 'key-c', 'pasted-code#state');
    expect(host.querySelector('[data-testid="device-login-auth-code"]')).toBeNull();
    expect(host.querySelector('[data-testid="device-login-code-sent"]')?.textContent)
      .toContain('Code sent to the host. Waiting for Claude to confirm the sign-in.');
    expect(host.querySelector('[role="alert"]')).toBeNull();

    deviceLogins.deviceLoginStatus.mockReturnValue(of({ ...awaiting, state: 'failed', verificationUrl: null,
      codeState: null, detail: 'Claude did not accept the authorization code.' }));
    component.refreshDeviceLogin();
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent)
      .toContain('Claude did not accept the authorization code. Start it again on this host.');
    expect(host.querySelector('[data-testid="device-login-code-sent"]')).toBeNull();
    expect(deviceLogins.submitDeviceLoginCode).toHaveBeenCalledTimes(2);
    fixture.destroy();
  });

  it('cancels its device sign-in session when the checklist is destroyed', () => {
    const fixture = TestBed.createComponent(FirstRunChecklistComponent);
    fixture.detectChanges();
    http.expectOne('/api/v1/installation').flush({ installationId: 'install-a', ownerBootstrapped: true });
    http.expectOne('/api/v1/projects').flush([]);
    const session = { handle: 'dlogin_b', state: 'running' as const, verificationUrl: null, userCode: null,
      sessionKey: 'key-b', expiresAt: new Date(Date.now() + 900_000).toISOString() };
    deviceLogins.cancelActiveDeviceLogin.mockClear();
    deviceLogins.startDeviceLogin.mockReturnValue(of(session));
    fixture.componentInstance.signIn({ ...readyBadge(), hostId: 'host-a' });
    deviceLogins.deviceLoginStatus.mockReturnValue(of({ ...session, sessionKey: null }));
    fixture.componentInstance.refreshDeviceLogin();
    fixture.destroy();
    expect(deviceLogins.cancelActiveDeviceLogin).toHaveBeenCalledWith(
      expect.objectContaining({ handle: 'dlogin_b', sessionKey: 'key-b', state: 'running' }));
  });
});
