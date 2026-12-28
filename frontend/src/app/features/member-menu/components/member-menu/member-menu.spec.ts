import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { AuthSessionState } from '../../../../services/auth.service';
import { MemberMenuComponent } from './member-menu';

describe('MemberMenuComponent', () => {
  const owner = signal(true);
  let anchor: HTMLButtonElement;
  let fixture: ComponentFixture<MemberMenuComponent>;
  let closed = 0;
  const row = (id: string) => document.querySelector<HTMLButtonElement>(`[data-testid="member-menu-item-${id}"]`);

  beforeEach(async () => {
    closed = 0;
    owner.set(true);
    anchor = document.createElement('button');
    document.body.append(anchor);
    TestBed.configureTestingModule({ imports: [MemberMenuComponent], providers: [provideHttpClient(), provideHttpClientTesting(), { provide: AuthSessionState, useValue: { owner, status: signal(null) } }] });
    // The player is deferred, so the test bed prepares the menu first.
    await TestBed.compileComponents();
    fixture = TestBed.createComponent(MemberMenuComponent);
    fixture.componentRef.setInput('member', { id: 'TMI-7', name: 'Avery' });
    fixture.componentRef.setInput('anchor', anchor);
    fixture.componentInstance.closed.subscribe(() => closed++);
  });
  afterEach(() => { fixture.destroy(); anchor.remove(); });

  it('offers the Owner all four ways', () => {
    fixture.detectChanges();
    expect(['listen', 'report', 'team', 'look'].map(id => row(id)?.disabled)).toEqual([false, false, false, false]);
  });

  it('keeps listening and the look for the Owner', () => {
    owner.set(false);
    fixture.detectChanges();
    expect(row('listen')!.disabled).toBe(true);
    expect(row('listen')!.textContent).toContain('Owner only');
    expect(row('team')!.disabled).toBe(false);
    expect(row('look')).toBeNull();
  });

  it('says so when the team cannot be read, and stays open until the window closes', async () => {
    fixture.detectChanges();
    row('listen')!.click();
    TestBed.inject(HttpTestingController).match(() => true).forEach(request => request.flush('', { status: 500, statusText: 'Server error' }));
    await fixture.whenStable();
    fixture.detectChanges();
    expect(document.querySelector('[data-testid="member-listen-failed"]')?.textContent).toContain('could not be read');
    expect(closed).toBe(0);
  });
});
