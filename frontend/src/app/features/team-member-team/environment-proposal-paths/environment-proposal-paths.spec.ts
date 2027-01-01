import { TestBed } from '@angular/core/testing';
import { EnvironmentProposalPathsComponent } from './environment-proposal-paths';

describe('EnvironmentProposalPathsComponent', () => {
  it('only renders a list for environment proposals', () => {
    const fixture = TestBed.createComponent(EnvironmentProposalPathsComponent);
    fixture.detectChanges();
    const host = fixture.nativeElement as HTMLElement;
    expect(host.querySelector('ul')).toBeNull();
    fixture.componentRef.setInput('paths', ['clusters/hosting/apps/family/release.env']);
    fixture.detectChanges();
    const existing = host.querySelector('li');
    expect(existing?.textContent).toBe('clusters/hosting/apps/family/release.env');
    expect(existing?.querySelectorAll('wbr').length).toBeGreaterThan(1);
    fixture.componentRef.setInput('paths', ['clusters/hosting/infrastructure/k3s/upgrade.yaml', 'clusters/hosting/apps/family/release.env']);
    fixture.detectChanges();
    expect(host.querySelectorAll('li')[1]).toBe(existing);
  });
});
