import { describe, expect, it } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideZonelessChangeDetection } from '@angular/core';
import { DialogComponent } from './dialog.component';

/**
 * Generated start test: creates the component and renders it once. A failed
 * creation or a failed first render fails the test. Stub missing providers and
 * seed required inputs in this file.
 */
describe('DialogComponent (smoke)', () => {
  it('compiles + instantiates without throwing', async () => {
    await TestBed.configureTestingModule({
      imports: [DialogComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    }).compileComponents();
    const fixture = TestBed.createComponent(DialogComponent);
    fixture.detectChanges();
    expect(fixture.componentInstance).toBeTruthy();
  });

  it('leaves the space key to the fields and buttons inside, without closing', async () => {
    await TestBed.configureTestingModule({
      imports: [DialogComponent],
      providers: [provideZonelessChangeDetection()],
    }).compileComponents();
    const fixture = TestBed.createComponent(DialogComponent);
    fixture.componentRef.setInput('title', 'Create a project');
    let closed = 0;
    fixture.componentInstance.backdropClick.subscribe(() => closed++);
    fixture.detectChanges();
    const space = new KeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true });
    fixture.nativeElement.querySelector('.dialog__body').dispatchEvent(space);
    expect(space.defaultPrevented).toBe(false);
    expect(closed).toBe(0);
  });
});
