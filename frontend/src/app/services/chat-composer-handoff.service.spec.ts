import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ChatComposerHandoffService, appendToDraft } from './chat-composer-handoff.service';

describe('ChatComposerHandoffService (AGT-5177)', () => {
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard');
  let writeText: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    TestBed.resetTestingModule();
    writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  });

  afterEach(() => {
    if (original) Object.defineProperty(navigator, 'clipboard', original);
    else delete (navigator as { clipboard?: unknown }).clipboard;
  });

  it('queues delivered text until a composer takes it and copies each delivery', () => {
    const handoff = TestBed.inject(ChatComposerHandoffService);

    handoff.deliver('  Reference to "A" (a.html):\n- [E1] One  ');
    handoff.deliver('Reference to "B" (b.html):');
    handoff.deliver('   ');

    expect(handoff.pending()).toBe('Reference to "A" (a.html):\n- [E1] One\n\nReference to "B" (b.html):');
    expect(writeText).toHaveBeenCalledTimes(2);
    expect(writeText).toHaveBeenLastCalledWith('Reference to "B" (b.html):');
    expect(handoff.take()).toBe('Reference to "A" (a.html):\n- [E1] One\n\nReference to "B" (b.html):');
    expect(handoff.pending()).toBeNull();
    expect(handoff.take()).toBeNull();
  });

  it('starts a message to a team member without touching the clipboard', () => {
    const handoff = TestBed.inject(ChatComposerHandoffService);
    handoff.address('@quinn');
    expect(handoff.take()).toBe('@quinn ');
    expect(writeText).not.toHaveBeenCalled();
  });

  it('appends after a typed draft and replaces an empty one', () => {
    expect(appendToDraft('', 'ref')).toBe('ref');
    expect(appendToDraft('  \n', 'ref')).toBe('ref');
    expect(appendToDraft('Please look at\n', 'ref')).toBe('Please look at\n\nref');
  });
});
