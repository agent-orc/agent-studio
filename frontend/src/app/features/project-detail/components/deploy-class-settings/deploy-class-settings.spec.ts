import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { DeployClassSettingsComponent } from './deploy-class-settings';

describe('DeployClassSettingsComponent', () => {
  const url = '/api/projects/Website/deploy/settings';

  it('loads the effective class and saves the Owner selection and hold', async () => {
    TestBed.configureTestingModule({
      imports: [DeployClassSettingsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(DeployClassSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Website');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http.expectOne(url).flush({ deployClass: 'K2', holdAutomatic: false, canEdit: true });
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const select = host.querySelector('select')!;
    const hold = host.querySelector('input')!;
    const save = host.querySelector('button')!;
    expect(select.value).toBe('K2');
    select.value = 'K1';
    hold.checked = true;
    save.click();
    const request = http.expectOne(url);
    expect(request.request.method).toBe('PUT');
    expect(request.request.body).toEqual({ deployClass: 'K1', holdAutomatic: true });
    request.flush({ deployClass: 'K1', holdAutomatic: true });
    fixture.detectChanges();
    expect(host.textContent).toContain('Deploy settings saved.');
    http.verify();
  });
});
