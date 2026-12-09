import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { AuthSessionState } from '../../../../services/auth.service';
import { WorkloadTrustSettingsComponent } from './workload-trust-settings.component';

describe('WorkloadTrustSettingsComponent', () => {
  it('resets the selected trust and accepts data only for the current project', async () => {
    TestBed.configureTestingModule({
      imports: [WorkloadTrustSettingsComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(),
        { provide: AuthSessionState, useValue: { status: signal({ profile: 'local' }) } }],
    });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(WorkloadTrustSettingsComponent);
    fixture.componentRef.setInput('projectName', 'Original');
    await fixture.whenStable();
    const original = http.expectOne('/api/projects/Original/workload-identity/targets');
    fixture.componentRef.setInput('projectName', 'Replacement');
    await fixture.whenStable();
    expect(original.cancelled).toBe(true);
    http.expectOne('/api/projects/Replacement/workload-identity/targets').flush([{
      id: 'fixture', kind: 'azure', environment: 'stage', issuer: 'https://issuer.example',
      subject: 'spiffe://studio.example/deploy/replacement/stage', audience: 'urn:fixture:federation',
      probeConfigured: false, setup: [{ label: 'Federated identity credential', text: '{}' }],
    }]);
    await fixture.whenStable();
    expect(fixture.nativeElement.textContent).toContain('spiffe://studio.example/deploy/replacement/stage');
    http.verify();
  });
});
