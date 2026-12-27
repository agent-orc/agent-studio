import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { ChangeDecisionListComponent } from './change-decision-list';

describe('ChangeDecisionListComponent (AGT-5403)', () => {
  it('says that there are no changes only after an answer, and offers a retry after a failure', () => {
    TestBed.configureTestingModule({ imports: [ChangeDecisionListComponent], providers: [provideZonelessChangeDetection()] });
    const fixture = TestBed.createComponent(ChangeDecisionListComponent);
    const root = fixture.nativeElement as HTMLElement;
    const retried = vi.fn();
    fixture.componentInstance.retry.subscribe(retried);
    fixture.detectChanges();
    expect(root.textContent).toContain('Loading changes…');
    expect(root.textContent).not.toContain('No changes recorded.');

    fixture.componentRef.setInput('failed', true);
    fixture.detectChanges();
    expect(root.textContent).toContain('not available');
    expect(root.textContent).not.toContain('No changes recorded.');
    root.querySelector('button')!.click();
    expect(retried).toHaveBeenCalledOnce();

    fixture.componentRef.setInput('failed', false);
    fixture.componentRef.setInput('entries', []);
    fixture.detectChanges();
    expect(root.textContent).toContain('No changes recorded.');
  });
});
