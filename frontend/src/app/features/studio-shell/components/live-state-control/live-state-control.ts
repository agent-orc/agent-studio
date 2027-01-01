import { AppTooltipDirective } from '@studio/ui/components/tooltip/app-tooltip.directive';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, effect, inject, input, output, signal, untracked, viewChild } from '@angular/core';
import { DatePipe } from '@angular/common';

import { StatusIndicatorComponent, type StatusTone } from '@studio/ui/components/status-indicator/status-indicator.component';
import { ModalStackService } from '@studio/ui/services/modal-stack.service';
import { UpdateClientService } from '../../../../services/update.service';
import { UpdateVersionBadgeComponent } from '../../../update';
import { LINE_STOP_LABEL, developDetail, developFailedCommands, developLabel, developStateKnown, developTone, developWaitReason, readDevelopState } from '../develop-state-indicator/develop-state';

/** The fields of `GET /api/system/version` the header reads. */
export interface LiveBuild {
  version: string | null;
  commit: string | null;
  tag?: string | null;
  deployedAt?: string | null;
  /** The commit of the interface while a quick change makes it differ from the server (AGT-5570). */
  interfaceCommit?: string | null;
}

const COMMIT = /^[a-f0-9]{7,40}$/i;

/** Both short commits while the interface runs a quick change; null when it is the one of the server. */
export function quickInterface(build: LiveBuild | null | undefined): { interface: string; server: string } | null {
  return build?.commit && build.interfaceCommit && build.interfaceCommit !== build.commit
    ? { interface: build.interfaceCommit.slice(0, 9), server: build.commit.slice(0, 9) }
    : null;
}

/**
 * One header button for the running build and the develop state (AGT-5402).
 * The button names the live version and, only when something is wrong, says
 * so in one or two words. Its panel holds the version, commit, last switch,
 * develop state with its reason and the way to Delivery.
 */
@Component({
  selector: 'app-live-state-control',
  standalone: true,
  imports: [AppTooltipDirective, DatePipe, StatusIndicatorComponent, UpdateVersionBadgeComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './live-state-control.html',
  styleUrl: './live-state-control.scss',
})
export class LiveStateControlComponent {
  readonly build = input<LiveBuild | null | undefined>(null);
  readonly project = input<string | null>(null);
  readonly deliveryRequested = output<void>();

  private readonly update = inject(UpdateClientService);
  private readonly modalStack = inject(ModalStackService);
  private readonly injector = inject(Injector);
  private readonly trigger = viewChild<ElementRef<HTMLButtonElement>>('trigger');
  private releaseModal: (() => void) | null = null;

  readonly updateCenter = this.update.enabled;
  readonly open = signal(false);
  readonly develop = readDevelopState(this.project);
  readonly developKnown = computed(() => developStateKnown(this.develop()));
  readonly developLabel = computed(() => developLabel(this.develop()));
  readonly developTone = computed(() => developTone(this.develop()));
  readonly developDetail = computed(() => developDetail(this.develop()));
  readonly developFailedCommands = computed(() => developFailedCommands(this.develop()));
  readonly developWaitReason = computed(() => developWaitReason(this.develop()));

  /** A build only counts as live when it reports a commit. */
  readonly live = computed(() => {
    const build = this.build();
    return build?.commit && COMMIT.test(build.commit) ? build : null;
  });
  readonly quickInterface = computed(() => quickInterface(this.live()));
  /** The version this installation should run: the Update Center's stable checkout, else the release tag. */
  readonly expectedVersion = computed(() => {
    const stable = this.updateCenter ? this.update.productVersion() : '';
    if (stable) return stable;
    const tag = this.live()?.tag;
    return tag && /^v\d/.test(tag) ? tag.slice(1) : null;
  });
  readonly versionDiffers = computed(() => {
    const running = this.live()?.version;
    const expected = this.expectedVersion();
    return !!running && !!expected && running !== expected;
  });
  readonly alert = computed(() => this.develop()?.lineStop ? LINE_STOP_LABEL
    : this.versionDiffers() ? 'Version differs' : null);
  readonly label = computed(() => {
    const live = this.live();
    const base = live ? 'Live' + (live.version ? ' ' + live.version : '') : null;
    const alert = this.alert();
    if (base) return alert ? `${base} · ${alert}` : base;
    return alert ?? (this.developKnown() ? this.developLabel() : null);
  });
  /** An unverified develop does not affect the live version, so it leaves the button of a live build alone. */
  readonly tone = computed<StatusTone>(() => {
    const develop = this.develop();
    if (develop?.lineStop) return 'danger';
    if (this.versionDiffers()) return 'warning';
    if (!this.developKnown()) return 'success';
    const unverified = develop?.developState === 'red' || develop?.developState === 'inconclusive';
    return this.live() && unverified ? 'success' : this.developTone();
  });
  readonly accessibleName = computed(() => `${this.label()}. ${this.open() ? 'Hide' : 'Show'} live state`);

  constructor() {
    effect(() => {
      if (this.open() && !this.releaseModal) {
        this.releaseModal = this.modalStack.push('live-state', () => this.close());
      } else if (!this.open() && this.releaseModal) {
        this.releaseModal();
        this.releaseModal = null;
      }
    });
    // Without a label the button and its panel are gone; release the Escape entry too.
    effect(() => { if (!this.label()) untracked(() => this.close(false)); });
    // The Update Center drawer replaces the panel when its badge opens it.
    effect(() => { if (this.update.centerOpen()) untracked(() => this.close(false)); });
    inject(DestroyRef).onDestroy(() => this.releaseModal?.());
  }

  toggle(): void {
    if (this.open()) {
      this.close();
      return;
    }
    this.open.set(true);
    afterNextRender(() => this.trigger()?.nativeElement.parentElement
      ?.querySelector<HTMLElement>('[data-testid="studio-live-panel"]')?.focus(), { injector: this.injector });
  }

  /** Escape and the outside click return focus to the button. */
  close(restoreFocus = true): void {
    if (!this.open()) return;
    this.open.set(false);
    if (restoreFocus) this.trigger()?.nativeElement.focus();
  }

  openDelivery(): void {
    this.close(false);
    this.deliveryRequested.emit();
  }
}
