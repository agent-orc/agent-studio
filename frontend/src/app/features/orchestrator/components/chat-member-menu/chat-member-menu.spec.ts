import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed, type ComponentFixture } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { ChatMemberMenuComponent } from './chat-member-menu';

const message = (id: string | null, name: string) => `<li ${id ? `data-author-id="${id}"` : ''}><header>
  <cac-participant-avatar><i>${name[0]}</i></cac-participant-avatar><span data-testid="conversation-message-author">${name}</span></header><p>Text</p></li>`;

describe('ChatMemberMenuComponent', () => {
  let host: HTMLElement;
  let fixture: ComponentFixture<ChatMemberMenuComponent>;
  const names = () => [...host.querySelectorAll<HTMLElement>('[data-testid="conversation-message-author"]')];
  const menu = () => document.querySelector('[data-testid="member-menu-panel"]');

  beforeEach(async () => {
    host = document.createElement('div');
    host.innerHTML = message('TMI-4', 'Jordan') + message('owner', 'Owner') + message('first', 'Team member') + message(null, 'Studio');
    document.body.append(host);
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    await TestBed.compileComponents();
    fixture = TestBed.createComponent(ChatMemberMenuComponent);
    fixture.componentRef.setInput('conversationHost', host);
    fixture.detectChanges();
  });
  afterEach(() => { fixture.destroy(); host.remove(); });

  it('makes only the names of members reachable, also of a later message', async () => {
    expect(names().map(name => name.getAttribute('role'))).toEqual(['button', null, null, null]);
    host.insertAdjacentHTML('beforeend', message('TMI-5', 'Riley'));
    await new Promise(resolve => setTimeout(resolve));
    expect(names().at(-1)!.getAttribute('aria-haspopup')).toBe('menu');
  });

  it('opens the menu from the picture and with the keyboard, and from nothing else', () => {
    for (const part of [host.querySelector('p')!, names()[1], names()[2]]) part.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    fixture.detectChanges();
    expect(menu()).toBeNull();
    host.querySelector('i')!.dispatchEvent(new MouseEvent('click', { bubbles: true }));
    fixture.detectChanges();
    expect(menu()?.getAttribute('aria-label')).toBe('Menu of Jordan');
    menu()!.querySelector<HTMLElement>('[data-testid="member-menu-item-team"]')!.click();
    fixture.detectChanges();
    expect(menu()).toBeNull();
    const enter = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
    names()[0].dispatchEvent(enter);
    fixture.detectChanges();
    expect(enter.defaultPrevented).toBe(true);
    expect(menu()).not.toBeNull();
  });
});
