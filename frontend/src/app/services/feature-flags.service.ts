import { Injectable, signal } from '@angular/core';

/**
 * Frontend-only feature flags and small display toggles persisted in
 * localStorage.
 *
 * Flags here are not user-facing settings. They are dev/QA hooks for in-flight
 * UI work. Tests flip them via `localStorage` before navigating, the way
 * Playwright already does for other persisted preferences.
 *
 * The Increment 3 shell (AGT-5019) is the only Studio layout; it has no flag.
 * A stored value of the retired layout flag is ignored.
 *
 * To switch the next-gen chat grammar off from the browser console:
 *
 *   localStorage.setItem('atp.flag.nextGenChat', '0'); location.reload();
 */
@Injectable({ providedIn: 'root' })
export class FeatureFlagsService {
  private static readonly KEY_PROTOCOL_TELEMETRY_OPEN = 'atp.ui.protocolTelemetryOpen';
  private static readonly KEY_NEXT_GEN_CHAT = 'atp.flag.nextGenChat';

  /**
   * Telemetry chips (rate limit, session, watchdog) on the task protocol
   * pane header. Hidden until the pane's "i" toggle reveals them.
   */
  readonly protocolTelemetryOpen = signal<boolean>(this.read(FeatureFlagsService.KEY_PROTOCOL_TELEMETRY_OPEN));

  /**
   * `Frontend:NextGenChat` - production rollout flag for the next-gen chat
   * conversation grammar inside the existing task Activity tab and project
   * side sheet.
   *
   * Default ON now that the single-pane conversation renderer is the
   * best-in-class chat view (single shared pane, coalesced agent turns,
   * parsed marker chips, CLI-agnostic tool runs, upgraded orchestrator
   * decisions). Absence of the storage key counts as opt-in; set the key
   * to '0' to fall back to the legacy activity-log view.
   *
   * See docs/mockups/chat-window-next-gen/integration-plan.md and
   * docs/mockups/chat-window-next-gen/host-inventory.md.
   */
  readonly nextGenChat = signal<boolean>(this.readWithDefault(FeatureFlagsService.KEY_NEXT_GEN_CHAT, true));

  setProtocolTelemetryOpen(open: boolean): void {
    this.protocolTelemetryOpen.set(open);
    this.write(FeatureFlagsService.KEY_PROTOCOL_TELEMETRY_OPEN, open);
  }

  setNextGenChat(on: boolean): void {
    this.nextGenChat.set(on);
    // Default is ON, so off must be written explicitly as '0' instead of
    // removing the key (a missing key is read as "use the default").
    this.writeExplicit(FeatureFlagsService.KEY_NEXT_GEN_CHAT, on);
  }

  private read(key: string): boolean {
    if (typeof window === 'undefined') return false;
    try {
      return window.localStorage?.getItem(key) === '1';
    } catch {
      return false;
    }
  }

  /**
   * Read a flag with an explicit default for the "key absent" case.
   * Treats '1' as on, '0' as explicit off, and missing key as the
   * caller-supplied default.
   */
  private readWithDefault(key: string, defaultValue: boolean): boolean {
    if (typeof window === 'undefined') return defaultValue;
    try {
      const raw = window.localStorage?.getItem(key);
      if (raw === '1') return true;
      if (raw === '0') return false;
      return defaultValue;
    } catch {
      return defaultValue;
    }
  }

  private write(key: string, value: boolean): void {
    if (typeof window === 'undefined') return;
    try {
      if (value) window.localStorage?.setItem(key, '1');
      else window.localStorage?.removeItem(key);
    } catch {
      /* storage may be blocked; signal still reflects the live value */
    }
  }

  /**
   * Like {@link write} but writes '0' for off instead of removing the key.
   * Used by flags whose default is ON: if we removed the key on off,
   * the next reload would read the default and silently re-enable the
   * flag the user just opted out of.
   */
  private writeExplicit(key: string, value: boolean): void {
    if (typeof window === 'undefined') return;
    try {
      window.localStorage?.setItem(key, value ? '1' : '0');
    } catch {
      /* storage may be blocked; signal still reflects the live value */
    }
  }
}
