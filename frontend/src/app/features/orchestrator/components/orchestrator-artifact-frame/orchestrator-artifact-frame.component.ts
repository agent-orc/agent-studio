import { ChangeDetectionStrategy, Component, ElementRef, HostListener, computed, inject, input, output, viewChild } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { DomSanitizer, type SafeHtml } from '@angular/platform-browser';
import { LoadingSurfaceComponent } from '@studio/ui/components/async-feedback/index';
import { StatusIndicatorComponent } from '@studio/ui/components/status-indicator/status-indicator.component';
import type { ArtifactElementRef, ArtifactVersion } from 'coding-agent-chat/core';
import { ChatArtifactsService } from '../../../../services/chat-artifacts.service';
import { buildIsolatedHtmlSrcdoc, readIsolatedHtmlElementRef } from '../../../../services/sandboxed-html.util';
import { artifactCommentLabel, artifactVersionNumber } from '../orchestrator-artifact-workspace/orchestrator-artifact-workspace.util';

/**
 * One stored version of a chat artifact (AGT-5168) in the isolated frame:
 * `sandbox="allow-scripts"` without `allow-same-origin` and the frame policy
 * without network. An Alt+click inside the frame becomes an element reference
 * for a click comment; the sender is checked against this frame.
 */
@Component({
  selector: 'app-orchestrator-artifact-frame',
  imports: [LoadingSurfaceComponent, StatusIndicatorComponent],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './orchestrator-artifact-frame.component.html',
  styleUrl: './orchestrator-artifact-frame.component.scss',
})
export class OrchestratorArtifactFrameComponent {
  readonly project = input.required<string>();
  /** The artifact name, which is also its panel id. */
  readonly name = input.required<string>();
  readonly version = input.required<ArtifactVersion>();
  /** An Alt+clicked element, already bound to this artifact and version. */
  readonly reference = output<ArtifactElementRef>();

  private readonly artifacts = inject(ChatArtifactsService);
  private readonly sanitizer = inject(DomSanitizer);
  private readonly frame = viewChild<ElementRef<HTMLIFrameElement>>('frame');

  readonly number = computed(() => artifactVersionNumber(this.version().id));
  readonly html = rxResource({
    params: () => {
      const version = this.number();
      return version === null ? undefined : { project: this.project(), name: this.name(), version };
    },
    stream: ({ params }) => this.artifacts.html(params.project, params.name, params.version),
  });
  readonly srcdoc = computed<SafeHtml | null>(() => {
    const html = this.html.hasValue() ? this.html.value() : '';
    return html ? this.sanitizer.bypassSecurityTrustHtml(buildIsolatedHtmlSrcdoc(html, { elementReferences: true })) : null;
  });
  readonly error = computed(() => {
    if (this.number() === null) return 'This version is unknown.';
    const status = (this.html.error() as { status?: number } | undefined)?.status;
    if (status === undefined) return null;
    return status === 503 ? 'This version is not ready yet. Try again in a minute.' : 'This version could not be loaded.';
  });

  @HostListener('window:message', ['$event'])
  onFrameMessage(event: MessageEvent): void {
    const frame = this.frame()?.nativeElement;
    if (!frame || event.source !== frame.contentWindow) return;
    const element = readIsolatedHtmlElementRef(event.data);
    if (!element) return;
    this.reference.emit({
      ...element,
      label: artifactCommentLabel(element, this.name(), this.version().id),
      artifactId: this.name(),
      versionId: this.version().id,
    });
  }
}
