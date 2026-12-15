import { TestBed } from '@angular/core/testing';
import { beforeEach, describe, expect, it } from 'vitest';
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

  it('ignores stored visibility from the retired persistent dock', () => {
    sessionStorage.setItem('atp.studio.orchestratorOpen.v1', '1');
    expect(TestBed.inject(OrchestratorPanelStateService).open()).toBe(false);
  });
});
