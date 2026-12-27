import { ChangeDetectionStrategy, Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { MobileRouteService } from '../../services/mobile-route.service';
import { MobileLinkDirective } from './mobile-link';

@Component({
  selector: 'app-mobile-link-host',
  imports: [MobileLinkDirective],
  templateUrl: './mobile-link.spec.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
class HostComponent {}

describe('MobileLinkDirective (AGT-5397)', () => {
  function setup() {
    const open = vi.fn();
    TestBed.configureTestingModule({ providers: [{ provide: MobileRouteService, useValue: { open } }] });
    const fixture = TestBed.createComponent(HostComponent);
    fixture.detectChanges();
    return { open, link: (fixture.nativeElement as HTMLElement).querySelector('a')! };
  }

  it('has a real address and goes through the phone route on a plain click', () => {
    const { open, link } = setup();
    expect(link.getAttribute('href')).toBe('#/m/team/member/prs_quinn');
    const click = new MouseEvent('click', { bubbles: true, cancelable: true });
    link.dispatchEvent(click);
    expect(click.defaultPrevented).toBe(true);
    expect(open).toHaveBeenCalledWith('team', ['member', 'prs_quinn']);
  });

  it('leaves a click with a modifier key to the browser', () => {
    const { open, link } = setup();
    link.addEventListener('click', event => {
      expect(event.defaultPrevented).toBe(false);
      event.preventDefault();
    });
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ctrlKey: true }));
    expect(open).not.toHaveBeenCalled();
  });
});
