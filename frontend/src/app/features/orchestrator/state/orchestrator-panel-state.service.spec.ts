import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ChatComposerHandoffService } from '../../../services/chat-composer-handoff.service';
import { OrchestratorPanelStateService } from './orchestrator-panel-state.service';

describe('OrchestratorPanelStateService', () => {
  beforeEach(() => {
    localStorage.clear();
    sessionStorage.clear();
    TestBed.resetTestingModule();
  });

  it('restores width and starts closed after reload', () => {
    const first = TestBed.inject(OrchestratorPanelStateService);
    expect(first.open()).toBe(false);

    first.setOpen(true);
    first.setWidth(720);
    TestBed.resetTestingModule();

    const restored = TestBed.inject(OrchestratorPanelStateService);
    expect(restored.open()).toBe(false);
    expect(restored.width()).toBe(720);
  });

  it('opens the dock when text is handed to the composer (AGT-5177)', () => {
    const panel = TestBed.inject(OrchestratorPanelStateService);
    TestBed.tick();
    expect(panel.open()).toBe(false);

    TestBed.inject(ChatComposerHandoffService).deliver('Reference to "Deploy" (docs/deploy.html):');
    TestBed.tick();

    expect(panel.open()).toBe(true);
  });

  it('opens the dock without a text for each request, and stays closed after a later handoff was taken', () => {
    const panel = TestBed.inject(OrchestratorPanelStateService);
    const handoff = TestBed.inject(ChatComposerHandoffService);
    for (let times = 0; times < 2; times++) {
      handoff.opened.update(count => count + 1);
      TestBed.tick();
      expect(panel.open()).toBe(true);
      expect(handoff.pending()).toBeNull();
      panel.setOpen(false);
    }
    handoff.address('@quinn');
    TestBed.tick();
    handoff.take();
    panel.setOpen(false);
    TestBed.tick();
    expect(panel.open()).toBe(false);
  });

  it('closes on navigation, but not before the composer took a waiting text (AGT-5397)', () => {
    const panel = TestBed.inject(OrchestratorPanelStateService);
    const handoff = TestBed.inject(ChatComposerHandoffService);
    handoff.address('@quinn');
    TestBed.tick();
    panel.closeOnNavigation();
    expect(panel.open()).toBe(true);

    handoff.take();
    panel.closeOnNavigation();
    expect(panel.open()).toBe(false);
  });

  it('ignores stored visibility from the retired persistent dock', () => {
    sessionStorage.setItem('atp.studio.orchestratorOpen.v1', '1');
    expect(TestBed.inject(OrchestratorPanelStateService).open()).toBe(false);
  });

  describe('beside a card page (AGT-5860)', () => {
    const room = { matches: true, resized: () => undefined as void, addEventListener: (_: string, listener: () => void) => { room.resized = listener; } };
    const screen = (wide: boolean) => {
      room.matches = wide;
      vi.stubGlobal('matchMedia', () => room);
    };
    afterEach(() => vi.unstubAllGlobals());

    it('is open with its own width and leaves with the card', () => {
      screen(true);
      const panel = TestBed.inject(OrchestratorPanelStateService);
      panel.onNavigation(true);
      expect([panel.open(), panel.width()]).toEqual([true, 336]);

      panel.setWidth(420);
      panel.onNavigation(false);
      expect([panel.open(), panel.width()]).toEqual([false, 640]);
      panel.onNavigation(true);
      expect(panel.width()).toBe(420);
    });

    it('stays closed on every card once the person closed it, until the person opens it', () => {
      screen(true);
      const panel = TestBed.inject(OrchestratorPanelStateService);
      panel.onNavigation(true);
      panel.setOpen(false);
      panel.onNavigation(true);
      expect(panel.open()).toBe(false);

      TestBed.resetTestingModule();
      const reloaded = TestBed.inject(OrchestratorPanelStateService);
      reloaded.onNavigation(true);
      expect(reloaded.open()).toBe(false);

      reloaded.setOpen(true);
      reloaded.leave();
      reloaded.onNavigation(true);
      expect(reloaded.open()).toBe(true);
    });

    it('makes room for the card when the window gets narrow and comes back when it gets wide', () => {
      screen(true);
      const panel = TestBed.inject(OrchestratorPanelStateService);
      panel.onNavigation(true);
      screen(false);
      room.resized();
      expect(panel.open()).toBe(false);
      screen(true);
      room.resized();
      expect(panel.open()).toBe(true);
    });

    it('is closed when a card opens without room beside it, and that is no choice of the person', () => {
      screen(false);
      const panel = TestBed.inject(OrchestratorPanelStateService);
      panel.onNavigation(true);
      expect(panel.open()).toBe(false);
      panel.setOpen(true);
      panel.setOpen(false);

      screen(true);
      panel.onNavigation(true);
      expect(panel.open()).toBe(true);
    });
  });
});
