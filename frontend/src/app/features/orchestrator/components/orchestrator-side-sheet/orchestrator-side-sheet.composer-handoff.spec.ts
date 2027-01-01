import { ChangeDetectionStrategy, Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { ChatComponent } from 'coding-agent-chat/composer';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ChatComposerHandoffService } from '../../../../services/chat-composer-handoff.service';
import { receiveComposerHandoff } from './orchestrator-side-sheet.composer-handoff';

@Component({
  selector: 'app-handoff-host',
  standalone: true,
  templateUrl: './orchestrator-side-sheet.composer-handoff.spec.html',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
class HandoffHostComponent {
  readonly composer = signal<ChatComponent | undefined>(undefined);
  readonly open = signal(false);
  constructor() { receiveComposerHandoff(this.composer, this.open); }
}

describe('receiveComposerHandoff (AGT-5177)', () => {
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard');

  afterEach(() => {
    if (original) Object.defineProperty(navigator, 'clipboard', original);
    else delete (navigator as { clipboard?: unknown }).clipboard;
  });

  beforeEach(() => {
    TestBed.resetTestingModule();
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: vi.fn().mockResolvedValue(undefined) } });
  });

  it('appends the handed-off text to the draft once the open sheet has a composer', () => {
    const fixture = TestBed.createComponent(HandoffHostComponent);
    const handoff = TestBed.inject(ChatComposerHandoffService);
    const composer = { draftText: 'Please check' } as ChatComponent;

    handoff.deliver('Reference to "Deploy" (docs/deploy.html):\n- [D1] Deploy tonight? -> Tonight');
    fixture.detectChanges();
    expect(handoff.pending()).not.toBeNull();

    fixture.componentInstance.composer.set(composer);
    fixture.detectChanges();
    expect(composer.draftText).toBe('Please check');

    fixture.componentInstance.open.set(true);
    fixture.detectChanges();
    expect(composer.draftText).toBe('Please check\n\nReference to "Deploy" (docs/deploy.html):\n- [D1] Deploy tonight? -> Tonight');
    expect(handoff.pending()).toBeNull();
  });
});
