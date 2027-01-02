import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { expect, it } from 'vitest';
import type { CardStatement } from '../../../../models/card-team.model';
import { CardChatOpeningComponent } from './card-chat-opening';

it('shows who says what and opens the text on request', () => {
  const statement: CardStatement = { roleId: 'review-lead', role: 'Review lead', memberId: 'riley', name: 'Riley', portraitUrl: null, state: 'fits',
    objections: 0, headline: 'The code is in order.', text: 'The change is small.', source: { label: 'Review round 3', at: null }, revision: '1' };
  TestBed.configureTestingModule({ providers: [provideZonelessChangeDetection()] });
  const fixture = TestBed.createComponent(CardChatOpeningComponent);
  fixture.componentRef.setInput('statements', [statement]);
  fixture.detectChanges();
  const host = fixture.nativeElement as HTMLElement;
  const text = () => host.querySelector<HTMLElement>('#card-opening-riley')!;
  expect(host.textContent).toContain('Riley, Review lead');
  expect(text().hidden).toBe(true);
  host.querySelector<HTMLButtonElement>('[data-testid="card-chat-opening-more"]')!.click();
  fixture.detectChanges();
  expect(text().hidden).toBe(false);

  fixture.componentRef.setInput('statements', [{ ...statement, text: statement.headline }]);
  fixture.detectChanges();
  expect(host.querySelector('[data-testid="card-chat-opening-more"]')).toBeNull();
});
