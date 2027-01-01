import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ExecutionAssignmentCardComponent } from './execution-assignment-card';
import { RemoteHostsService, type RemoteHost } from '../../../remote-hosts';
import { AuthSessionState } from '../../../../services/auth.service';
import { TaskService } from '../../../../services/task.service';

describe('ExecutionAssignmentCardComponent', () => {
  it('warns when automatic pickup is routed local and coding is denied', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'auto', executionLocation: 'local', localCodingAdmitted: false },
    });
    flushHostRegistryFailure(http);
    fixture.detectChanges();

    const hostSelect = fixture.nativeElement.querySelector('#project-execution-host-select');
    expect(hostSelect.querySelector('option:disabled').hasAttribute('title')).toBe(false);
    expect(fixture.nativeElement.querySelector('#execution-unavailable-reasons').textContent)
      .toContain('Local: Local coding is disabled');
    expect(fixture.nativeElement.querySelector('[data-testid="local-coding-disabled-warning"]')?.textContent)
      .toContain('Local coding is disabled');
    expect(fixture.nativeElement.querySelector('[data-testid="project-execution-probe"]')?.disabled).toBe(true);
    expect(fixture.nativeElement.textContent).toContain('Select a remote runner to check delivery readiness.');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('loads and persists the project-dedicated host assignment', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'manual', executionLocation: 'local', integrationBranch: 'develop' },
    });
    flushHostRegistryFailure(http);

    TestBed.inject(RemoteHostsService).hosts.update(hosts => [...hosts, {
      id: 'agent-runner-01', role: 'remote', serviceRole: 'coding', status: 'online',
    } as RemoteHost]);

    fixture.componentRef.setInput('nextStep', 'Verify commands');
    fixture.componentInstance.assign('agent-runner-01');
    const request = http.expectOne('/api/projects/Agent%20Studio/execution-runner');
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ executionLocation: 'agent-runner-01' });
    request.flush({ pickupMode: 'manual', executionLocation: 'agent-runner-01' });

    expect(fixture.componentInstance.selectedHostId()).toBe('agent-runner-01');
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="project-execution-save-confirmation"]')?.textContent)
      .toBe('Execution location saved. Next step: Verify commands.');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('updates the Task Server pin while preserving managed placement requirements and slots', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    TestBed.inject(AuthSessionState).status.set({ profile: 'networked', standaloneTaskServer: true,
      authenticated: true, bootstrapRequired: false, user: null });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Demo');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/projects').flush([{ projectId: 'demo-id', name: 'Demo', workspaceId: 'ws' }]);
    const url = '/api/v1/projects/demo-id/placement';
    const current = { pinnedRunnerId: 'runner-a', requiredCapabilities: ['platform:linux'], maxParallelism: 3, version: 4 };
    http.expectOne(url).flush(current);
    http.match('/api/v1/management/remote-hosts').forEach(request => request.flush([], { status: 503, statusText: 'Unavailable' }));
    TestBed.inject(RemoteHostsService).hosts.set([{
      id: 'host-b', clientId: 'runner-b', role: 'remote', serviceRole: 'coding', status: 'online',
    } as RemoteHost]);
    fixture.componentInstance.assign('runner-b');
    const update = http.expectOne({ method: 'PUT', url });
    expect(update.request.body).toEqual({ pinnedRunnerId: 'runner-b', requiredCapabilities: ['platform:linux'],
      maxParallelism: 3, expectedVersion: 4 });
    update.flush({}, { status: 409, statusText: 'Conflict' });
    http.expectOne('/api/v1/projects').flush([{ projectId: 'demo-id', name: 'Demo', workspaceId: 'ws' }]);
    http.expectOne(url).flush({ ...current, version: 5 });
    expect(fixture.componentInstance.selectedHostId()).toBe('runner-a');
    fixture.componentInstance.assign('runner-b');
    const retry = http.expectOne({ method: 'PUT', url });
    expect(retry.request.body.expectedVersion).toBe(5);
    retry.flush({ ...current, pinnedRunnerId: 'runner-b', version: 6 });
    expect(fixture.componentInstance.selectedHostId()).toBe('runner-b');
    http.expectOne('/api/v1/management/host-releases').flush([]);
    http.expectOne('/api/v1/management/provider-refusals?days=14').flush([]);
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('persists local as the canonical execution location', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'auto', executionLocation: 'agent-runner-01', localCodingAdmitted: true },
    });
    flushHostRegistryFailure(http);

    fixture.componentInstance.assign('local');
    const request = http.expectOne('/api/projects/Agent%20Studio/execution-runner');
    expect(request.request.body).toEqual({ executionLocation: 'local' });
    request.flush({ pickupMode: 'auto', executionLocation: 'local' });

    expect(fixture.componentInstance.selectedHostId()).toBe('local');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('offers Any Linux host, lists qualifying hosts, probes per host and switches back to one host', async () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'auto', executionLocation: 'run-host-a', maxParallelism: 2 },
    });
    flushHostRegistryFailure(http);
    const linux = (id: string, fresh = true) => ({
      id, name: id, role: 'remote', serviceRole: 'coding', status: 'online', os: 'Linux',
      address: null, clientId: id, lastHeartbeatAt: null, uptimeLabel: null, stats: null, cliQuotas: [],
      capabilities: ['platform:linux'],
      capabilityHealth: [{ key: 'platform:linux', isFresh: fresh }],
    }) as unknown as RemoteHost;
    TestBed.inject(RemoteHostsService).hosts.set([
      linux('run-host-a'),
      { ...linux('kori'), projectPreflights: [{
        projectId: 'PROJ-001', projectName: 'Agent Studio', targetBranch: 'main', status: 'ready', detail: 'ok',
      }] } as unknown as RemoteHost,
      linux('stale-host', false),
      { ...linux('no-health'), capabilityHealth: [] } as unknown as RemoteHost,
      { ...linux('review-only'), serviceRole: 'review' } as RemoteHost,
    ]);
    fixture.detectChanges();

    const select: HTMLSelectElement = fixture.nativeElement.querySelector('[data-testid="project-execution-host-select"]');
    const option = select.querySelector<HTMLOptionElement>('option[value="class:linux"]');
    expect(option?.textContent?.trim()).toBe('Any Linux host');

    fixture.componentInstance.assign('class:linux');
    const save = http.expectOne('/api/projects/Agent%20Studio/execution-runner');
    expect(save.request.body).toEqual({ executionLocation: 'class:linux' });
    save.flush({ pickupMode: 'auto', executionLocation: 'class:linux' });
    fixture.detectChanges();

    expect(fixture.componentInstance.selectedHostId()).toBe('class:linux');
    expect(fixture.nativeElement.querySelector('[data-testid="project-execution-class-limit"]')?.textContent)
      .toContain('up to 2 parallel runs');
    expect(fixture.componentInstance.qualifyingHosts().map(host => host.id)).toEqual(['run-host-a', 'kori']);
    expect(fixture.nativeElement.querySelector('[data-testid="project-execution-selected-host"]')).toBeNull();

    fixture.componentInstance.selectProbeHost('kori');
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="project-delivery-preflight"]')?.textContent)
      .toContain('Delivery preflight passed');
    const probe = fixture.componentInstance.runProbe();
    const probeRequest = http.expectOne('/api/projects/Agent%20Studio/execution-readiness-probe');
    expect(probeRequest.request.body).toEqual({ hostId: 'kori' });
    const passed = ['code', 'branch', 'toolchain', 'noop'].map(key => ({ key, label: key, detail: 'ok', passed: true }));
    probeRequest.flush(passed);
    await probe;
    expect(fixture.componentInstance.probePassed()).toBe(true);

    // kori drops out: the fallback host must not inherit kori's result.
    const hosts = TestBed.inject(RemoteHostsService).hosts;
    hosts.set(hosts().filter(host => host.id !== 'kori'));
    fixture.detectChanges();
    expect(fixture.componentInstance.probeHost()?.id).toBe('run-host-a');
    expect(fixture.componentInstance.probePassed()).toBe(false);

    fixture.componentInstance.assign('run-host-a');
    const back = http.expectOne('/api/projects/Agent%20Studio/execution-runner');
    expect(back.request.body).toEqual({ executionLocation: 'run-host-a' });
    back.flush({ pickupMode: 'auto', executionLocation: 'run-host-a' });
    fixture.detectChanges();
    expect(fixture.componentInstance.selectedClass()).toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="project-execution-class"]')).toBeNull();
    expect(fixture.componentInstance.probeHost()?.id).toBe('run-host-a');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('changes pickup mode without changing a remote execution location', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'auto', executionLocation: 'agent-runner-01' },
    });
    flushHostRegistryFailure(http);

    fixture.componentInstance.setPickupMode('paused');
    const request = http.expectOne('/api/projects/Agent%20Studio/execution-runner');
    expect(request.request.body).toEqual({ pickupMode: 'paused' });
    request.flush({ pickupMode: 'paused', executionLocation: 'agent-runner-01' });

    expect(fixture.componentInstance.pickupMode()).toBe('paused');
    expect(TestBed.inject(TaskService).projectPickupModes()['Agent Studio']).toBe('paused');
    expect(fixture.componentInstance.selectedHostId()).toBe('agent-runner-01');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });

  it('uses the server probe for a main-integrating project with a ready delivery preflight', async () => {
      TestBed.configureTestingModule({
        imports: [ExecutionAssignmentCardComponent],
        providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
      });
      const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
      fixture.componentRef.setInput('projectName', 'Agent Studio');
      fixture.detectChanges();

      const http = TestBed.inject(HttpTestingController);
      http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
        'Agent Studio': { pickupMode: 'auto', executionLocation: 'agent-runner-01', integrationBranch: 'main' },
      });
      flushHostRegistryFailure(http);
      fixture.componentInstance.hostRegistry.hosts.update((hosts) => [...hosts, {
        id: 'agent-runner-01', name: 'agent-runner-01', role: 'remote', serviceRole: 'coding',
        address: null, clientId: 'agent-runner-01', status: 'online', os: 'Linux',
        lastHeartbeatAt: null, uptimeLabel: null, stats: null,
        capabilities: [], cliQuotas: [],
      } as RemoteHost]);

      const probe = fixture.componentInstance.runProbe();
      const request = http.expectOne('/api/projects/Agent%20Studio/execution-readiness-probe');
      expect(request.request.method).toBe('POST');
      expect(request.request.body).toEqual({ hostId: 'agent-runner-01' });
      request.flush([
        { key: 'code', label: 'Code channel', passed: true, detail: 'Delivery preflight passed.' },
        { key: 'branch', label: 'Integration branch', passed: true, detail: 'Integration branch main is available.' },
        { key: 'toolchain', label: 'Toolchain', passed: true, detail: 'Detected stack is available.' },
        { key: 'noop', label: 'Host readiness', passed: true, detail: 'Host is online.' },
      ]);
      await probe;

      expect(fixture.componentInstance.checks().map((check) => [check.key, check.state])).toEqual([
        ['code', 'passed'],
        ['branch', 'passed'],
        ['toolchain', 'passed'],
        ['noop', 'passed'],
      ]);
      expect(fixture.componentInstance.probePassed()).toBe(true);
      expect(fixture.componentInstance.checks()[1].label).toBe('Integration branch');
      flushRunnerInfrastructureFailures(http);
      http.verify();
  });

  it('shows the assigned project delivery failure, reason, and provider refusal', () => {
    TestBed.configureTestingModule({
      imports: [ExecutionAssignmentCardComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(ExecutionAssignmentCardComponent);
    fixture.componentRef.setInput('projectName', 'Agent Studio');
    fixture.detectChanges();

    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/projects/settings?project=Agent%20Studio').flush({
      'Agent Studio': { pickupMode: 'auto', executionLocation: 'agent-runner-01' },
    });
    const clients = http.match('/api/clients');
    clients.forEach(request => request.flush([]));
    http.expectOne('/api/v1/management/remote-hosts').flush([]);
    http.expectOne('/api/v1/management/links').flush([]);
    http.expectOne('/api/v1/management/host-releases').flush({
      observedAt: '2026-09-15T12:00:00Z', stable: { version: '0.3.0' }, behindCount: 0, hosts: [],
    });
    http.expectOne('/api/v1/management/provider-refusals?days=14').flush([{
      day: '2026-09-18', model: 'gpt-6-astra', count: 1,
      refusals: ['unsupported_parameter access_programs.cyber'],
    }]);
    TestBed.inject(RemoteHostsService).hosts.set([{
      id: 'agent-runner-01', name: 'Runner 01', role: 'remote', address: null,
      clientId: 'agent-runner-01', status: 'online', os: 'Linux', lastHeartbeatAt: null,
      uptimeLabel: null, capabilities: ['git'], cliQuotas: [], stats: null,
      projectPreflights: [{
        projectId: 'PROJ-001', projectName: 'Agent Studio', registrationFingerprint: 'b'.repeat(64),
        repositoryUrl: 'https://example.test/studio.git', fetchUrl: 'https://example.test/studio.git',
        pushUrl: 'https://example.test/studio.git', targetBranch: 'develop', status: 'failed',
        detail: 'write probe failed: permission denied', checkedAt: '2026-07-22T10:00:00Z',
      }],
    }]);
    fixture.detectChanges();

    const status = fixture.nativeElement.querySelector('[data-testid="project-delivery-preflight"]');
    expect(status?.textContent).toContain('blocked');
    expect(status?.textContent).toContain('Target develop');
    expect(status?.textContent).toContain('permission denied');
    const refusal = fixture.nativeElement.querySelector('[data-testid="project-provider-refusal"]');
    expect(refusal?.textContent).toContain('gpt-6-astra');
    expect(refusal?.textContent).toContain('unsupported_parameter access_programs.cyber');
    flushRunnerInfrastructureFailures(http);
    http.verify();
  });
});

function flushRunnerInfrastructureFailures(http: HttpTestingController): void {
  for (const request of http.match('/api/v1/management/runner-infrastructure-failures')) request.flush([]);
  for (const request of http.match('/api/deploy/run-hosts')) request.flush([]);
  for (const request of http.match('/api/host/filesystems')) request.flush(
    { error: 'host disk telemetry unavailable in component unit test' },
    { status: 503, statusText: 'Service Unavailable' },
  );
}

function flushHostRegistryFailure(http: HttpTestingController): void {
  http.expectOne('/api/clients').flush(
    { error: 'registry unavailable in component unit test' },
    { status: 503, statusText: 'Service Unavailable' },
  );
}
