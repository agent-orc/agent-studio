import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import { DecisionKeyChipsComponent } from './decision-key-chips.component';

describe('DecisionKeyChipsComponent', () => {
  function render(text: string | null) {
    TestBed.configureTestingModule({ imports: [DecisionKeyChipsComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(DecisionKeyChipsComponent);
    fixture.componentRef.setInput('text', text);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('lists each decision key of the text once as a link with the decision popover', () => {
    const element = render('Follow DEC-AGT-12 and DEC-INST-3; DEC-AGT-12 again.');
    const chips = [...element.querySelectorAll<HTMLAnchorElement>('[data-testid="decision-key-chip"]')];

    expect(chips.map(chip => chip.textContent?.trim())).toEqual(['DEC-AGT-12', 'DEC-INST-3']);
    expect(chips[0].getAttribute('href')).toBe('#/decisions/DEC-AGT-12');
    expect(chips[0].getAttribute('aria-haspopup')).toBe('dialog');
  });

  it('renders nothing for a text without a decision key', () => {
    expect(render('No decision here, only AGT-12.').querySelector('[data-testid="decision-key-chips"]')).toBeNull();
  });
});
