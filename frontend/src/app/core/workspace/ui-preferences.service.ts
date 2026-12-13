import { DestroyRef, computed, inject, Injectable, signal } from '@angular/core';

/**
 * Core workspace service (F03, formerly the Cycle 9 shell feature service): durable user-interface preferences
 * that survive across reloads. Lifted out of `app.ts` per ADR-0034 so
 * the shell stops owning persistence wiring for prefs that have
 * nothing to do with kanban data flow.
 *
 * Browser-local signals persist through reload and mirror sibling-tab writes.
 * Surface density is independent of the retired compactCards preference.
 *
 * `startResize` lives here because the drag handlers it installs
 * directly call `sideSheetWidth.set` on every mousemove and persist
 * on mouseup; keeping that flow inside the service avoids leaking
 * "I am editing the side-sheet width right now" state into the shell.
 *
 * F24: a `storage` listener mirrors writes from sibling browser tabs
 * back into the local signals so two tabs of the same app converge on
 * a shared UI posture within a single event loop. localStorage is
 * already the persistence channel; the `storage` event is the only
 * way one tab finds out the other one wrote.
 */
export type SurfaceDensity = 'compact' | 'default' | 'cozy';
const STORAGE_KEY_SURFACE_DENSITY = 'atp.studio.surfaceDensity.v1';

function surfaceDensity(value: string | null): SurfaceDensity {
  return value === 'default' || value === 'cozy' ? value : 'compact';
}

const STORAGE_KEY_TASK_NAV = 'taskNavCollapsed';
// AGT-2035: the card-density feature was abolished. `compactCards` is no longer
// a live preference; the key is proactively cleared on boot (see constructor).
const STORAGE_KEY_COMPACT_CARDS = 'compactCards';
const STORAGE_KEY_SIDE_SHEET_WIDTH = 'sideSheetWidth';
const STORAGE_KEY_GROUP_BY_DOSSIER = 'boardGroupByDossier';
const STORAGE_KEY_OPEN_PROJECT_CHAT_ON_ENTRY = 'atp.studio.openProjectChatOnEntry.v1';
const STORAGE_KEY_CHAT_METADATA = 'atp.studio.chatMetadata.enabled.v1';
// AGT-1812: the standalone Orchestrator-settings modal was retired into the
// consolidated Settings view (Global → Orchestrator, deep-linkable by URL hash),
// so its bespoke localStorage open-flag is no longer a live preference; the key
// is proactively cleared on boot (see constructor).
const STORAGE_KEY_ORCHESTRATOR_SETTINGS_OPEN = 'orchestratorSettingsOpen';
const STORAGE_KEY_TREE_METRICS = 'atp.studio.explorer.metrics';

@Injectable({ providedIn: 'root' })
export class UiPreferencesService {
  private readonly destroyRef = inject(DestroyRef);
  private readonly density = signal<SurfaceDensity>(this.savedSurfaceDensity());
  readonly surfaceDensity = this.density.asReadonly();

  readonly taskNavCollapsed = signal<boolean>(localStorage.getItem(STORAGE_KEY_TASK_NAV) === '1');
  readonly treeMetricView = signal<'numbers' | 'dots'>(
    localStorage.getItem(STORAGE_KEY_TREE_METRICS) === 'dots' ? 'dots' : 'numbers',
  );
  readonly sideSheetWidth = signal<number>(
    parseInt(localStorage.getItem(STORAGE_KEY_SIDE_SHEET_WIDTH) ?? '280'),
  );
  /** Project Chat is the standard project entry unless the operator opts out. */
  readonly openProjectChatOnEntry = signal<boolean>(
    localStorage.getItem(STORAGE_KEY_OPEN_PROJECT_CHAT_ON_ENTRY) !== '0',
  );
  readonly chatMetadataOverride = signal<boolean | null>(
    localStorage.getItem(STORAGE_KEY_CHAT_METADATA) === '0' ? false
      : localStorage.getItem(STORAGE_KEY_CHAT_METADATA) === '1' ? true : null,
  );
  readonly chatMetadataProjectDefault = signal(true);
  readonly chatMetadataEnabled = computed(() =>
    this.chatMetadataOverride() ?? this.chatMetadataProjectDefault());

  /**
   * Board Dossier grouping toggle. When on, the board renders Dossier groups
   * instead of the lane columns. Persisted
   * so the operator's preferred board shape survives reloads.
   */
  readonly groupByDossier = signal<boolean>(localStorage.getItem(STORAGE_KEY_GROUP_BY_DOSSIER) === '1');

  private resizing = false;

  constructor() {
    this.reflectSurfaceDensity();
    // AGT-2035 migration: drop the abolished card-density preference so a stale
    // value can never resurrect compact rendering.
    try { localStorage.removeItem(STORAGE_KEY_COMPACT_CARDS); } catch { /* ignore */ }
    // AGT-1812 migration: the Orchestrator-settings modal was retired into the
    // consolidated Settings view (Global → Orchestrator), which owns its own URL
    // hash. Drop the modal's stale open-flag so a saved '1' can never try to
    // reopen a component that no longer exists.
    try { localStorage.removeItem(STORAGE_KEY_ORCHESTRATOR_SETTINGS_OPEN); } catch { /* ignore */ }
    if (typeof window !== 'undefined') {
      window.addEventListener('storage', this.onStorageEvent);
      this.destroyRef.onDestroy(() => window.removeEventListener('storage', this.onStorageEvent));
    }
  }

  /**
   * F24: cross-tab sync. The `storage` event only fires in OTHER tabs
   * when localStorage changes - never in the tab that did the write -
   * so we can mirror unconditionally without re-entry. We tolerate
   * `null` newValue (key cleared) by falling back to the documented
   * default; corrupt int parses fall back to the same default the
   * constructor used.
   */
  private readonly onStorageEvent = (e: StorageEvent): void => {
    if (e.storageArea !== null && e.storageArea !== localStorage) return;
    switch (e.key) {
      case null:
      case STORAGE_KEY_SURFACE_DENSITY:
        this.density.set(surfaceDensity(e.newValue));
        this.reflectSurfaceDensity();
        return;
      case STORAGE_KEY_TASK_NAV:
        this.taskNavCollapsed.set(e.newValue === '1');
        return;
      case STORAGE_KEY_SIDE_SHEET_WIDTH: {
        const parsed = parseInt(e.newValue ?? '280');
        this.sideSheetWidth.set(Number.isFinite(parsed) ? parsed : 280);
        return;
      }
      case STORAGE_KEY_GROUP_BY_DOSSIER:
        this.groupByDossier.set(e.newValue === '1');
        return;
      case STORAGE_KEY_OPEN_PROJECT_CHAT_ON_ENTRY:
        this.openProjectChatOnEntry.set(e.newValue !== '0');
        return;
      case STORAGE_KEY_TREE_METRICS:
        this.treeMetricView.set(e.newValue === 'dots' ? 'dots' : 'numbers');
        return;
      default:
        return;
    }
  };

  private savedSurfaceDensity(): SurfaceDensity {
    try { return surfaceDensity(localStorage.getItem(STORAGE_KEY_SURFACE_DENSITY)); }
    catch { return 'compact'; }
  }

  private reflectSurfaceDensity(): void {
    document.documentElement.dataset['studioDensity'] = this.surfaceDensity();
  }

  setSurfaceDensity(value: SurfaceDensity): void {
    this.density.set(value);
    this.reflectSurfaceDensity();
    try { localStorage.setItem(STORAGE_KEY_SURFACE_DENSITY, value); } catch { /* storage blocked */ }
  }

  setTaskNavCollapsed(collapsed: boolean): void {
    this.taskNavCollapsed.set(collapsed);
    localStorage.setItem(STORAGE_KEY_TASK_NAV, collapsed ? '1' : '0');
  }

  setTreeMetricView(value: 'numbers' | 'dots'): void {
    this.treeMetricView.set(value);
    localStorage.setItem(STORAGE_KEY_TREE_METRICS, value);
  }

  setOpenProjectChatOnEntry(open: boolean): void {
    this.openProjectChatOnEntry.set(open);
    localStorage.setItem(STORAGE_KEY_OPEN_PROJECT_CHAT_ON_ENTRY, open ? '1' : '0');
  }

  setChatMetadataOverride(enabled: boolean): void {
    this.chatMetadataOverride.set(enabled);
    localStorage.setItem(STORAGE_KEY_CHAT_METADATA, enabled ? '1' : '0');
  }

  toggleGroupByDossier(): void {
    const value = !this.groupByDossier();
    this.groupByDossier.set(value);
    localStorage.setItem(STORAGE_KEY_GROUP_BY_DOSSIER, value ? '1' : '0');
  }


  /**
   * Side-sheet drag handler. Adds a `body.resizing` class while drag
   * is active so the cursor stays as the resize affordance even when
   * the pointer leaves the handle. Min width 200 px; no max - the
   * sheet can grow as wide as the viewport allows.
   */
  startResize(event: MouseEvent): void {
    event.preventDefault();
    this.resizing = true;
    document.body.classList.add('resizing');

    const startX = event.clientX;
    const startWidth = this.sideSheetWidth();

    const onMouseMove = (e: MouseEvent) => {
      if (!this.resizing) return;
      const deltaX = e.clientX - startX;
      const newWidth = Math.max(200, startWidth + deltaX);
      this.sideSheetWidth.set(newWidth);
    };

    const onMouseUp = () => {
      this.resizing = false;
      document.body.classList.remove('resizing');
      localStorage.setItem(STORAGE_KEY_SIDE_SHEET_WIDTH, this.sideSheetWidth().toString());
      document.removeEventListener('mousemove', onMouseMove);
      document.removeEventListener('mouseup', onMouseUp);
    };

    document.addEventListener('mousemove', onMouseMove);
    document.addEventListener('mouseup', onMouseUp);
  }
}
