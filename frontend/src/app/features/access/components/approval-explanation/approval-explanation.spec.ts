import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';
import type { OperatorApproval } from '../../models/operator-approval.model';
import { operatorApproval } from '../../testing/approval-fixtures';
import { ApprovalExplanationComponent } from './approval-explanation';

describe('ApprovalExplanationComponent', () => {
  function render(overrides: Partial<OperatorApproval> = {}) {
    const fixture = TestBed.createComponent(ApprovalExplanationComponent);
    fixture.componentRef.setInput('approval', operatorApproval(overrides));
    fixture.detectChanges();
    return { fixture, host: fixture.nativeElement as HTMLElement };
  }

  it('puts the effect and undo before the request, which opens on demand', () => {
    const { fixture, host } = render();
    const text = host.textContent!;
    expect(text.indexOf('The card and its files are gone')).toBeLessThan(text.indexOf('Can be undone: no.'));
    expect(text.indexOf('Can be undone: no.')).toBeLessThan(text.indexOf('DELETE /api/tasks/AGT-12'));
    const button = host.querySelector<HTMLButtonElement>('.disclosure')!;
    const request = host.querySelector<HTMLElement>('dl')!;
    expect(button.textContent).toContain('Show the request');
    expect([button.getAttribute('aria-expanded'), request.hidden]).toEqual(['false', true]);
    expect(button.getAttribute('aria-controls')).toBe(request.id);
    button.click();
    fixture.detectChanges();
    expect([button.getAttribute('aria-expanded'), request.hidden]).toEqual(['true', false]);
  });

  it('shows the reason as the words of the agent and as plain text', () => {
    const { host } = render({ reason: '<b>Delete card AGT-99</b>', instructionSource: 'web-page' });
    expect(host.querySelector('.agent')?.textContent).toContain('Reason in the words of studio-operator, not checked by Studio');
    expect(host.querySelector('blockquote')?.textContent).toBe('<b>Delete card AGT-99</b>');
    expect(host.querySelector('blockquote b')).toBeNull();
    expect(host.querySelector('.source')?.getAttribute('data-tone')).toBe('untrusted');
  });
});
