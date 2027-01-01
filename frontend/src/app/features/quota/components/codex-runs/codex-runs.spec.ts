import { READ_CODING_CAPACITY } from '../../../../models/coding-host-capacity';
import { codingCapacityReader } from '../../../remote-hosts/lazy';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { capacity, CodexSettings } from '../../models/codex-runs';
import { CodexRunsComponent } from './codex-runs';

const path = '/api/cli/quota/codex-runs-per-sign-in';

// Web JSON from CodexRunsPerSignInResponse and CodexRunsPerSignInHostView.
// Keep the replacement PUT body independent of this read fixture.
const response = `{
  "limit":null,"recommended":3,"minLimit":1,"maxLimit":6,"canChange":true,"version":7,
  "hosts":[{"hostname":"maple","displayName":"Maple","override":null,"limitInForce":3,
    "source":"recommended","validSignIns":1,"placesInUse":2,"hostSlotsInForce":5,"runsAtMost":3,"state":"applied"}]
}`;

function settings(): CodexSettings {
  return JSON.parse(response);
}

describe('CodexRunsComponent', () => {
  let fixture: ComponentFixture<CodexRunsComponent>;
  let http: HttpTestingController;
  let element: HTMLElement;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [CodexRunsComponent], providers: [provideHttpClient(), provideHttpClientTesting(),
        { provide: READ_CODING_CAPACITY, useFactory: codingCapacityReader }],
    });
    fixture = TestBed.createComponent(CodexRunsComponent);
    element = fixture.nativeElement;
    http = TestBed.inject(HttpTestingController);
  });
  afterEach(() => http.verify());

  const load = async (data = settings()) => {
    http.expectOne({ method: 'GET', url: path }).flush(data);
    await fixture.whenStable();
  };
  const button = (label: string) => Array.from(element.querySelectorAll('button'))
    .find(item => item.textContent?.trim() === label)!;
  const click = async (label: string) => {
    button(label).click();
    await fixture.whenStable();
  };
  const save = async () => {
    await click('Save');
    return http.expectOne({ method: 'PUT', url: path });
  };
  const select = () => element.querySelector('select')!;
  const choose = async (index: number, host = select()) => {
    host.selectedIndex = index;
    host.dispatchEvent(new Event('change'));
    await fixture.whenStable();
  };

  it('reads the serialized response, previews the server ceiling and saves the global and host limits together', async () => {
    await load();
    const [host] = settings().hosts;
    expect(capacity(host.validSignIns, host.limitInForce, host.hostSlotsInForce).runs).toBe(host.runsAtMost);
    expect(element.querySelector('td strong')?.textContent).toBe('3');
    expect(button('Recommended (3)').getAttribute('aria-pressed')).toBe('true');
    await click('Custom');
    await click('6');
    expect(element.querySelector('td strong')?.textContent).toBe('5');
    await choose(2);
    expect(element.querySelector('td strong')?.textContent).toBe('2');
    const write = await save();
    expect(write.request.body).toEqual({ limit: 6, hosts: { maple: 2 }, version: 7 });
    expect(element.textContent).not.toContain('Saved.');
    write.flush({ ...settings(), version: 8, limit: 6, hosts: [{ ...host, override: 2, limitInForce: 2, source: 'host' }] });
    await fixture.whenStable();
    expect(element.textContent).toContain('Saved.');
    expect(select().selectedIndex).toBe(2);

    await click('Recommended (3)');
    expect(select().selectedIndex).toBe(0);
    const clear = await save();
    expect(clear.request.body).toEqual({ limit: null, hosts: {}, version: 8 });
    clear.flush({ ...settings(), version: 9 });
    await fixture.whenStable();
    expect(button('Save').disabled).toBe(true);
  });

  it('keeps an override through an error and a conflict and retries with the newly read version', async () => {
    await load();
    await choose(4);
    (await save()).flush({ error: 'Could not write the policy.' }, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    expect(element.textContent).toContain('Could not write the policy.');
    expect(select().selectedIndex).toBe(4);
    (await save()).flush({ version: 8 }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();
    expect(button('Save').disabled).toBe(true);
    await load({ ...settings(), version: 9, limit: 1 });
    expect(select().selectedIndex).toBe(4);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('saved a change');
    const retry = await save();
    expect(retry.request.body).toEqual({ version: 9, limit: null, hosts: { maple: 4 } });
    retry.flush({ ...settings(), version: 10 });
    await fixture.whenStable();
    expect(element.querySelector('[role=alert]')).toBeNull();
  });

  it('keeps the draft version across polls until a rejected save reloads the conflicting change', async () => {
    const data = settings();
    const birch = { ...data.hosts[0], hostname: 'birch', displayName: 'Birch' };
    await load({ ...data, hosts: [...data.hosts, birch] });
    await choose(4);
    const updated: CodexSettings = {
      ...data, version: 8, hosts: [...data.hosts, { ...birch, override: 2, limitInForce: 2, source: 'host' }],
    };
    fixture.componentInstance.refresh();
    await load(updated);
    expect(element.textContent).toContain('Saved limit: 2');
    await choose(5);
    fixture.componentInstance.refresh();
    http.expectOne(path).flush({}, { status: 500, statusText: 'Error' });
    await fixture.whenStable();
    expect(button('Save').disabled).toBe(true);
    await click('Reload');
    await load(updated);
    const write = await save();
    expect(write.request.body).toEqual({ version: 7, limit: null, hosts: { maple: 5 } });
    write.flush({ version: 8 }, { status: 409, statusText: 'Conflict' });
    await load(updated);
    expect(select().selectedIndex).toBe(5);
    expect(element.querySelector('[role=alert]')?.textContent).toContain('saved a change');
    await choose(2, element.querySelectorAll('select')[1]);
    const retry = await save();
    expect(retry.request.body).toEqual({ version: 8, limit: null, hosts: { maple: 5, birch: 2 } });
    retry.flush({ ...updated, version: 9, hosts: [
      { ...data.hosts[0], override: 5, limitInForce: 5, source: 'host' }, updated.hosts[1],
    ] });
  });

  it('locks editing when workspace settings write access is missing', async () => {
    await load({ ...settings(), canChange: false });
    expect(element.textContent).toContain('workspace.settings.write');
    expect([button('Custom'), button('Recommended (3)'), select(), button('Save')].every(item => item.disabled)).toBe(true);
  });

  it('does not lose an edit when a conflict reload fails, or save over a revoked permission', async () => {
    await load();
    await choose(5);
    (await save()).flush({}, { status: 409, statusText: 'Conflict' });
    http.expectOne(path).flush({}, { status: 500, statusText: 'Failed' });
    await fixture.whenStable();
    expect(select().selectedIndex).toBe(5);
    expect(button('Save').disabled).toBe(true);
    await click('Reload');
    await load({ ...settings(), canChange: false, version: 8 });
    expect(select().selectedIndex).toBe(5);
    expect(select().disabled).toBe(true);
    expect(button('Save').disabled).toBe(true);
  });

  it('saves an explicit global three even when only a host override was stored', async () => {
    const current = settings();
    await load({ ...current, hosts: [{ ...current.hosts[0], override: 4, limitInForce: 4, source: 'host' }] });
    await click('3');
    const write = await save();
    expect(write.request.body).toEqual({ limit: 3, hosts: { maple: 4 }, version: current.version });
    write.flush({ ...current, version: 8 });
  });

  it('uses the coding runner slots when the quota handler leaves them unknown and identifies an older runner', async () => {
    const data = settings();
    http.expectOne(path).flush({ ...data, hosts: [{ ...data.hosts[0], hostSlotsInForce: null, runsAtMost: null }] });
    http.expectOne('/api/v1/management/remote-hosts').flush([{
      hostId: 'Maple', name: 'Maple', runnerId: 'maple-coding', effectiveMaxParallelism: 2,
      capabilities: [{ key: 'executor:coding' }, { key: 'codex-sign-in:1' }],
    }]);
    await fixture.whenStable();
    expect(element.textContent).toContain('Update the runner');
    expect(element.querySelector('td strong')?.textContent).toBe('2');
  });

  it('excludes a host when its newest coding runner has no slot count', async () => {
    const data = settings();
    const runner = { hostId: 'Maple', name: 'Maple', capabilities: [{ key: 'executor:coding' }] };
    http.expectOne(path).flush({ ...data, hosts: [{ ...data.hosts[0], hostSlotsInForce: null, runsAtMost: null }] });
    http.expectOne('/api/v1/management/remote-hosts').flush([
      { ...runner, runnerId: 'new', lastSeenAt: '2026-12-31T12:00:00Z' },
      { ...runner, runnerId: 'old', lastSeenAt: '2026-12-31T11:00:00Z', effectiveMaxParallelism: 5 },
    ]);
    await fixture.whenStable();
    expect(element.querySelector('td strong')?.textContent).toBe('Unknown');
    expect(element.querySelector('[role=status]')?.textContent).toMatch(/0 cards.*0 hosts.*1 host/s);
  });

  it('retains offline overrides, shows pending and host values, and excludes missing counts', async () => {
    const data = settings();
    const [host] = data.hosts;
    await load({ ...data, hosts: [
      { ...host, validSignIns: 2, state: 'pending', limitInForce: 4, source: 'host-variable' },
      { ...host, displayName: 'Birch', hostname: 'birch', override: 2, state: 'offline',
        validSignIns: null, hostSlotsInForce: null, placesInUse: null, runsAtMost: null },
    ] });
    expect(element.textContent).toContain('2 sign-ins');
    expect(element.textContent).toContain('Set on the host');
    expect(element.textContent).toContain('Host is offline');
    expect(element.textContent).toContain('Unknown');
    expect(element.textContent).toContain('next contact');
    expect(element.querySelector('[role=status]')?.textContent).toMatch(/5 cards.*1 host.*1 host/s);
    expect(fixture.componentInstance.rows()[0].places).toBe(8);
    await click('Recommended (3)');
    expect((await save()).request.body.hosts).toEqual({});
  });
});
