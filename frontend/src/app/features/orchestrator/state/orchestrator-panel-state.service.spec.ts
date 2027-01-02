import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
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
});
