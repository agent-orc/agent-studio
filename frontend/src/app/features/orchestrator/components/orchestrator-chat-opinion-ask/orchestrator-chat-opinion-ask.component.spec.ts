import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { describe, expect, it, vi } from 'vitest';
import { OrchestratorChatOpinionAskComponent } from './orchestrator-chat-opinion-ask.component';

describe('OrchestratorChatOpinionAskComponent (AGT-5103)', () => {
  function mount() {
    TestBed.configureTestingModule({
      imports: [OrchestratorChatOpinionAskComponent], providers: [provideZonelessChangeDetection()],
    });
    const fixture = TestBed.createComponent(OrchestratorChatOpinionAskComponent);
    fixture.detectChanges();
    return { fixture, button: (fixture.nativeElement as HTMLElement).querySelector('button')! };
  }

  it('names the action and asks once per click', () => {
    const { fixture, button } = mount();
    const asked = vi.fn();
    fixture.componentInstance.ask.subscribe(asked);
    expect(button.textContent?.trim()).toBe('Ask with second opinion');
    button.click();
    expect(asked).toHaveBeenCalledTimes(1);
  });
});
