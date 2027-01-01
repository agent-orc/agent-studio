import { DestroyRef, Directive, ElementRef, computed, inject, input, output } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ChatComponent } from 'coding-agent-chat/composer';
import type { ChatDraftAttachment } from 'coding-agent-chat/core';
import { TaskService } from '../../../../services/task.service';
import {
  CHAT_ATTACHMENT_ACCEPT, CHAT_IMAGE_MAX_BYTES, chatAttachmentCapability, classifyChatAttachment, estimateTextTokens,
} from '../../chat-attachment-policy';
import { contextSourceId, type OrchestratorContextSourceOption } from '../../models/orchestrator-context-source.model';
import type { OrchestratorChatAttachment, OrchestratorContextReference } from '../../models/orchestrator.model';
import { orchestratorContextErrorMessage } from './orchestrator-context-key.util';

/**
 * CH-11: attachment intake for the side sheet's `<cac-chat>`. The library
 * stages images and renders their thumbnails, but accepts any `image/*`,
 * only images, and names no file in its size message. This directive takes
 * the attach button, paste and drop first (capture phase), applies the chat
 * attachment policy, stages accepted images as library drafts, uploads text
 * files at once as explicit context sources (`textAttached`), and shows each
 * refusal in the library's attachment message line.
 */
@Directive({
  selector: 'cac-chat[appChatAttachments]',
  exportAs: 'chatAttachments',
})
export class OrchestratorChatAttachmentsDirective {
  readonly project = input.required<string | null>({ alias: 'appChatAttachments' });
  readonly attachmentCli = input<string | null>(null);
  readonly attachmentExecution = input<string | null | undefined>(null);
  /** A text file was stored; the host adds it to the next message's explicit context. */
  readonly textAttached = output<OrchestratorContextSourceOption>();

  readonly maxImageBytes = CHAT_IMAGE_MAX_BYTES;
  readonly capability = computed(() => chatAttachmentCapability({
    project: this.project(), cliType: this.attachmentCli(), executionKind: this.attachmentExecution(),
  }));

  private readonly chat = inject(ChatComponent);
  private readonly tasks = inject(TaskService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef).nativeElement;
  private picker: HTMLInputElement | null = null;

  constructor() {
    this.host.addEventListener('click', this.onClick, true);
    this.host.addEventListener('paste', this.onPaste, true);
    this.host.addEventListener('drop', this.onDrop, true);
    inject(DestroyRef).onDestroy(() => {
      this.host.removeEventListener('click', this.onClick, true);
      this.host.removeEventListener('paste', this.onPaste, true);
      this.host.removeEventListener('drop', this.onDrop, true);
    });
  }

  /** Store the staged images of one message; the send body carries the returned paths. */
  async uploadImages(project: string, drafts: readonly ChatDraftAttachment[]): Promise<OrchestratorChatAttachment[]> {
    const stored: OrchestratorChatAttachment[] = [];
    for (const draft of drafts) {
      const result = await firstValueFrom(this.tasks.uploadOrchestratorChatAttachment(project, draft.file, draft.file.name));
      stored.push({ alt: draft.alt, relativePath: result.relativePath });
    }
    return stored;
  }

  /** Take files from a pick, paste or drop: stage images, store text, report refusals. */
  async intake(files: readonly File[]): Promise<void> {
    const project = this.project();
    const capability = this.capability();
    if (!project || !capability.allowed) return;
    const messages: string[] = [];
    const texts: File[] = [];
    for (const file of files) {
      const decision = classifyChatAttachment(file, capability);
      if (decision.kind === 'rejected') messages.push(decision.message);
      else if (decision.kind === 'image') this.stageImage(file);
      else texts.push(file);
    }
    this.chat.attachmentError.set(messages.join(' ') || null);
    for (const file of texts) {
      const message = await this.attachText(project, file);
      if (message) messages.push(message);
    }
    this.chat.attachmentError.set(messages.join(' ') || null);
  }

  private async attachText(project: string, file: File): Promise<string | null> {
    let text: string;
    try {
      text = new TextDecoder('utf-8', { fatal: true }).decode(await file.arrayBuffer());
    } catch {
      text = '\0';
    }
    if (text.includes('\0')) return `${file.name} is not a UTF-8 text file.`;
    try {
      const stored = await firstValueFrom(this.tasks.uploadOrchestratorChatAttachment(project, file, file.name));
      const reference: OrchestratorContextReference = {
        kind: 'chat-attachment', reference: stored.relativePath, projectId: project,
      };
      this.textAttached.emit({
        id: contextSourceId(reference),
        category: 'files',
        label: file.name,
        detail: 'Attached text file',
        estimateTokens: estimateTextTokens(text),
        reference,
      });
      return null;
    } catch (error) {
      return `${file.name} could not be attached: ${orchestratorContextErrorMessage(error, 'the upload failed')}`;
    }
  }

  private stageImage(file: File): void {
    const draft: ChatDraftAttachment = {
      id: `attachment-${Date.now()}-${this.chat.drafts().length}`,
      file,
      alt: file.name || 'Pasted image',
      previewUrl: URL.createObjectURL(file),
    };
    this.chat.drafts.update(drafts => [...drafts, draft]);
  }

  private readonly onClick = (event: MouseEvent): void => {
    if (!(event.target instanceof Element) || !event.target.closest('[data-testid="chat-attach"]')) return;
    event.preventDefault();
    event.stopPropagation();
    this.openPicker();
  };

  private readonly onPaste = (event: ClipboardEvent): void => {
    const files = Array.from(event.clipboardData?.files ?? []);
    if (files.length === 0 || !this.capability().allowed) return;
    event.preventDefault();
    event.stopPropagation();
    void this.intake(files);
  };

  private readonly onDrop = (event: DragEvent): void => {
    const files = Array.from(event.dataTransfer?.files ?? []);
    if (files.length === 0 || !this.capability().allowed) return;
    event.preventDefault();
    event.stopPropagation();
    this.chat.isDragging.set(false);
    void this.intake(files);
  };

  private openPicker(): void {
    if (!this.picker) {
      const picker = document.createElement('input');
      picker.type = 'file';
      picker.multiple = true;
      picker.accept = CHAT_ATTACHMENT_ACCEPT;
      picker.addEventListener('change', () => {
        const files = Array.from(picker.files ?? []);
        picker.value = '';
        void this.intake(files);
      });
      this.picker = picker;
    }
    this.picker.click();
  }
}
