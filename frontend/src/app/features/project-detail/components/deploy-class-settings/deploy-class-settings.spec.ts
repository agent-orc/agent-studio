import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { DeployClassSettingsComponent } from './deploy-class-settings';

describe('DeployClassSettingsComponent', () => {
  const url = '/api/projects/Website/deploy/settings';
  const note = 'This application has no Beta. Declare one in the deploy settings.';

  function render(settings: object) {
    TestBed.configureTestingModule({
      imports: [DeployClassSettingsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DeployClassSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush(settings);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    return { fixture, http, host, quick: host.querySelector<HTMLSelectElement>('#quick-changes-select')! };
  }

  it('offers the server choice on Studio only and saves it with the other settings', () => {
    const settings = { deployClass: 'K2', holdAutomatic: false, betaReleaseBy: 'owner', quickChanges: 'beta-and-master' };
    const { host, http, fixture } = render({ ...settings, isStudio: true, canEdit: true });
    const field = host.querySelector<HTMLSelectElement>('#quick-scope')!;
    expect(field.value).toBe('interface');
    field.value = 'interface-and-server';
    field.dispatchEvent(new Event('change'));
    host.querySelector('button')!.click();
    const update = http.expectOne(url);
    fixture.detectChanges();
    expect(field.disabled).toBe(true);
    expect(update.request.body.quickScope).toBe('interface-and-server');
    update.flush({ ...settings, isStudio: true, quickScope: 'interface-and-server' });
    fixture.detectChanges();
    expect(field.disabled).toBe(false);
    expect(field.value).toBe('interface-and-server');
    http.verify();
  });

  it('says why Studio holds a project only while its stored settings are unreadable', () => {
    const settings = { deployClass: 'K2', holdAutomatic: true, quickChanges: 'off', betaReleaseBy: 'owner', canEdit: true };
    const holdReason = 'The deploy settings could not be read.';
    const { host, fixture, http } = render({ ...settings, holdReason });
    const notice = () => host.querySelector('[data-testid="deploy-hold-reason"]');
    expect(notice()?.textContent).toContain(holdReason);
    fixture.componentRef.setInput('projectName', 'Other');
    fixture.detectChanges();
    http.expectOne('/api/projects/Other/deploy/settings').flush({ ...settings, holdReason: null });
    fixture.detectChanges();
    expect(notice()).toBeNull();
    http.verify();
  });

  it('displays the saved scope read-only for a Studio viewer', () => {
    const { host, http } = render({ isStudio: true, canEdit: false, quickScope: 'interface-and-server' });
    const field = host.querySelector<HTMLSelectElement>('#quick-scope')!;
    expect(field.value).toBe('interface-and-server');
    expect(field.disabled).toBe(true);
    expect(host.querySelector('button')).toBeNull();
    http.verify();
  });

  it('loads the effective settings and saves the Owner selection, hold and quick changes', () => {
    const { fixture, http, host, quick } = render({
      deployClass: 'K2', holdAutomatic: false, quickChanges: 'off', quickChangesNote: null, betaReleaseBy: 'release-manager', canEdit: true,
    });
    const select = host.querySelector<HTMLSelectElement>('#deploy-class-select')!;
    const hold = host.querySelector('input')!;
    expect(select.value).toBe('K2');
    expect(host.querySelector('#quick-scope')).toBeNull();
    expect(quick.value).toBe('off');
    expect([...quick.options].map(option => option.text)).toEqual(['Off', 'Beta only', 'Beta and Master']);
    expect(host.textContent).toContain('Small changes go live after a short check. All tests run afterwards.');
    expect(host.textContent).not.toContain(note);
    select.value = 'K1';
    hold.checked = true;
    quick.value = 'beta-and-master';
    host.querySelector('button')!.click();
    const request = http.expectOne(url);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ deployClass: 'K1', holdAutomatic: true, quickChanges: 'beta-and-master',
      betaReleaseBy: 'release-manager' });
    request.flush({ deployClass: 'K1', holdAutomatic: true, quickChanges: 'beta-and-master', quickChangesNote: note,
      betaReleaseBy: 'release-manager' });
    fixture.detectChanges();
    expect(quick.value).toBe('beta-and-master');
    expect(host.textContent).toContain(note);
    expect(host.textContent).toContain('Deploy settings saved.');
    http.verify();
  });

  it('saves who releases the Beta and shows the Owner for class K3', () => {
    const { fixture, http, host } = render({
      deployClass: 'K2', holdAutomatic: false, quickChanges: 'off', quickChangesNote: null, betaReleaseBy: 'owner', canEdit: true,
    });
    const releaseBy = host.querySelector<HTMLSelectElement>('#beta-release-by-select')!;
    const pick = (select: HTMLSelectElement, value: string) => {
      select.value = value;
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    };
    expect(releaseBy.value).toBe('owner');
    expect([...releaseBy.options].map(option => option.text)).toEqual(['Owner', 'Release manager']);
    pick(releaseBy, 'release-manager');
    pick(host.querySelector<HTMLSelectElement>('#deploy-class-select')!, 'K3');
    expect(releaseBy.value).toBe('owner');
    expect(releaseBy.disabled).toBe(true);
    expect(host.textContent).toContain('Class K3 stays with the Owner.');
    pick(host.querySelector<HTMLSelectElement>('#deploy-class-select')!, 'K2');
    expect(releaseBy.value).toBe('release-manager');
    host.querySelector('button')!.click();
    const request = http.expectOne(url);
    expect(request.request.body).toEqual({ deployClass: 'K2', holdAutomatic: false, quickChanges: 'off', betaReleaseBy: 'release-manager' });
    request.flush({ deployClass: 'K2', holdAutomatic: false, quickChanges: 'off', quickChangesNote: null, betaReleaseBy: 'release-manager' });
    http.verify();
  });

  it('saves the goal and the hold line, and shows why the server refuses them', () => {
    const settings = { deployClass: 'K2', holdAutomatic: false, quickChanges: 'beta', quickChangesNote: null, betaReleaseBy: 'owner' };
    const { fixture, http, host } = render({ ...settings, quickChangeGoal: 95, quickChangeHoldLine: 90, canEdit: true });
    const goal = host.querySelector<HTMLInputElement>('#quick-change-goal')!;
    const holdLine = host.querySelector<HTMLInputElement>('#quick-change-hold-line')!;
    const save = () => {
      host.querySelector('button')!.click();
      fixture.detectChanges();
    };
    expect([goal.value, holdLine.value]).toEqual(['95', '90']);
    goal.value = '';
    save();
    http.expectNone(url);
    expect(host.textContent).toContain('Enter the goal and the hold line as whole numbers from 50 to 99.');

    goal.value = '93';
    holdLine.value = '93';
    save();
    const refused = http.expectOne(url);
    expect(refused.request.body).toMatchObject({ quickChangeGoal: 93, quickChangeHoldLine: 93 });
    refused.flush({ error: 'The hold line of quick changes must be lower than the goal.' }, { status: 400, statusText: 'Bad Request' });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toBe('The hold line of quick changes must be lower than the goal.');
    expect(goal.value).toBe('93');

    holdLine.value = '88';
    save();
    http.expectOne(url).flush({ ...settings, quickChangeGoal: 93, quickChangeHoldLine: 88 });
    fixture.detectChanges();
    expect([goal.value, holdLine.value]).toEqual(['93', '88']);
    expect(host.textContent).toContain('Deploy settings saved.');
    http.verify();
  });

  it.each(['off', 'beta', 'beta-and-master'])('warns that the program of Agent Studio is missing with quick changes %s', quickChanges => {
    const offline = 'Quick changes need the program studio-quick on the Studio host.';
    const { http, host, quick } = render({
      deployClass: 'K2', holdAutomatic: false, quickChanges, quickChangesNote: offline, betaReleaseBy: 'owner', canEdit: true,
    });
    expect(quick.value).toBe(quickChanges);
    expect(host.querySelector('[data-testid="quick-changes-note"]')?.textContent).toBe(offline);
    http.verify();
  });

  it('shows the quick changes value read-only to a person who is not the Owner', () => {
    const { http, host, quick } = render({
      deployClass: 'K2', holdAutomatic: false, quickChanges: 'beta', quickChangesNote: note, quickChangeGoal: 95, quickChangeHoldLine: 90, canEdit: false,
    });
    expect(quick.value).toBe('beta');
    expect(quick.disabled).toBe(true);
    expect(host.querySelector<HTMLInputElement>('#quick-change-goal')?.disabled).toBe(true);
    expect(host.querySelector<HTMLInputElement>('#quick-change-hold-line')?.disabled).toBe(true);
    expect(host.textContent).toContain(note);
    expect(host.querySelector('button')).toBeNull();
    http.verify();
  });
});
