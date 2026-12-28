import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { roleId } from '../../models/team-brief';
import { MobileFaceComponent } from './mobile-face';

describe('MobileFaceComponent', () => {
  it('shows the portrait of the role, the first letter without one, and tries again for another role', async () => {
    TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(MobileFaceComponent);
    const root = fixture.nativeElement as HTMLElement;
    fixture.componentRef.setInput('role', 'surveyor');
    fixture.componentRef.setInput('name', 'quinn');
    fixture.componentRef.setInput('size', 'chat');
    await fixture.whenStable();
    expect(root.className).toBe('m-face m-face--chat');
    expect(root.querySelector('img')?.getAttribute('src')).toBe('assets/portraits/surveyor.svg');
    root.querySelector('img')!.dispatchEvent(new Event('error'));
    await fixture.whenStable();
    expect(root.querySelector('img')).toBeNull();
    expect(root.textContent?.trim()).toBe('Q');
    fixture.componentRef.setInput('role', 'chief-of-staff');
    await fixture.whenStable();
    expect(root.querySelector('img')?.getAttribute('src')).toBe('assets/portraits/chief-of-staff.svg');
  });

  it('finds the role id of a title', () => {
    expect(['Chief of staff', 'Deployment and hosting', 'Review', 'Quality lead'].map(roleId))
      .toEqual(['chief-of-staff', 'deployment-hosting', 'review-lead', 'quality-lead']);
  });
});
