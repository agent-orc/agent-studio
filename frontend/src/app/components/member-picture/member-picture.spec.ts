import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import { MemberPictureComponent } from './member-picture';

it('shows the picture of the team file, else the initials', () => {
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(MemberPictureComponent);
  const host = fixture.nativeElement as HTMLElement;
  fixture.componentRef.setInput('member', { memberId: 'riley', name: 'Riley Stone', portraitUrl: null });
  fixture.detectChanges();
  expect(host.querySelector('img')).toBeNull();
  expect(host.textContent!.trim()).toBe('RS');

  fixture.componentRef.setInput('member', { memberId: 'riley', name: 'Riley Stone', portraitUrl: '/portraits/riley.png' });
  fixture.detectChanges();
  expect(host.querySelector('img')!.getAttribute('src')).toBe('/portraits/riley.png');
});
