import { TestBed } from '@angular/core/testing';
import { FeatureFlagsService } from './feature-flags.service';

const KEY_TELEMETRY = 'atp.ui.protocolTelemetryOpen';
const KEY_NEXT_GEN_CHAT = 'atp.flag.nextGenChat';

describe('FeatureFlagsService', () => {
  beforeEach(() => {
    localStorage.removeItem(KEY_TELEMETRY);
    localStorage.removeItem(KEY_NEXT_GEN_CHAT);
  });

  function build(): FeatureFlagsService {
    TestBed.configureTestingModule({ providers: [FeatureFlagsService] });
    return TestBed.inject(FeatureFlagsService);
  }

  afterEach(() => {
    TestBed.resetTestingModule();
    localStorage.removeItem(KEY_TELEMETRY);
    localStorage.removeItem(KEY_NEXT_GEN_CHAT);
  });

  it('keeps the protocol telemetry chips hidden until the toggle reveals them', () => {
    let svc = build();
    expect(svc.protocolTelemetryOpen()).toBe(false);
    svc.setProtocolTelemetryOpen(true);
    expect(localStorage.getItem(KEY_TELEMETRY)).toBe('1');

    TestBed.resetTestingModule();
    svc = build();
    expect(svc.protocolTelemetryOpen()).toBe(true);
    svc.setProtocolTelemetryOpen(false);
    expect(localStorage.getItem(KEY_TELEMETRY)).toBeNull();
  });

  it('reads nextGenChat as true when the key is absent (new default)', () => {
    const svc = build();
    expect(svc.nextGenChat()).toBe(true);
  });

  it('reads nextGenChat as true when the key is "1"', () => {
    localStorage.setItem(KEY_NEXT_GEN_CHAT, '1');
    const svc = build();
    expect(svc.nextGenChat()).toBe(true);
  });

  it('reads nextGenChat as false when the key is explicit "0"', () => {
    localStorage.setItem(KEY_NEXT_GEN_CHAT, '0');
    const svc = build();
    expect(svc.nextGenChat()).toBe(false);
  });

  it('setNextGenChat(false) persists "0" so the next reload stays off', () => {
    const svc = build();
    svc.setNextGenChat(false);
    expect(localStorage.getItem(KEY_NEXT_GEN_CHAT)).toBe('0');
    expect(svc.nextGenChat()).toBe(false);
  });

  it('setNextGenChat(true) persists "1"', () => {
    localStorage.setItem(KEY_NEXT_GEN_CHAT, '0');
    const svc = build();
    expect(svc.nextGenChat()).toBe(false);
    svc.setNextGenChat(true);
    expect(localStorage.getItem(KEY_NEXT_GEN_CHAT)).toBe('1');
    expect(svc.nextGenChat()).toBe(true);
  });
});
