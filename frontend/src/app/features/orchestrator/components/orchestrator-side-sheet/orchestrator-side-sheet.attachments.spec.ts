import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { ChatComponent } from 'coding-agent-chat/composer';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { OrchestratorChatAttachmentsDirective } from './orchestrator-side-sheet.attachments';
import { OrchestratorSideSheetComponent } from './orchestrator-side-sheet.component';

const ROUTE = '/api/runner/project:demo-project/orchestrator-chat';
const UPLOAD = '/api/runner/demo-project/orchestrator-chat/attachments';

/** CH-11: images and text files in the side sheet composer. */
describe('OrchestratorSideSheetComponent attachments', () => {
  const originalCreate = URL.createObjectURL;
  beforeEach(() => {
    sessionStorage.removeItem('atp.studio.orchestratorOpen.v1');
    URL.createObjectURL = () => 'blob:preview';
  });
  afterEach(() => {
    URL.createObjectURL = originalCreate;
  });

  async function makeFixture() {
    await TestBed.configureTestingModule({
      imports: [OrchestratorSideSheetComponent],
      providers: [provideZonelessChangeDetection(), provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
    const fixture = TestBed.createComponent(OrchestratorSideSheetComponent);
    fixture.componentRef.setInput('projects', ['demo-project']);
    fixture.componentRef.setInput('composerContext', { project: 'demo-project', surface: 'Board' });
    fixture.componentInstance.activeProject.set('demo-project');
    fixture.detectChanges();
    const host = fixture.debugElement.query(By.directive(OrchestratorChatAttachmentsDirective));
    return {
      fixture,
      http: TestBed.inject(HttpTestingController),
      root: fixture.nativeElement as HTMLElement,
      intake: host.injector.get(OrchestratorChatAttachmentsDirective),
      chat: host.injector.get(ChatComponent),
    };
  }

  const tick = () => new Promise(resolve => setTimeout(resolve));
  /** The first send loads the lazy send-body chunk, so the upload starts a few ticks later. */
  async function nextUpload(http: HttpTestingController) {
    for (let attempt = 0; attempt < 100; attempt++) {
      const [request] = http.match(UPLOAD);
      if (request) return request;
      await tick();
    }
    return http.expectOne(UPLOAD);
  }

  it('stages a pasted image as a draft, uploads it on send and puts its path in the turn body', async () => {
    const { fixture, http, root, chat } = await makeFixture();
    const image = new File([new Uint8Array([137, 80, 78, 71])], 'shot.png', { type: 'image/png' });
    const paste = new Event('paste', { bubbles: true, cancelable: true });
    Object.defineProperty(paste, 'clipboardData', { value: { files: [image] } });

    root.querySelector('[data-testid="chat-input"]')!.dispatchEvent(paste);
    await tick();
    fixture.detectChanges();

    expect(paste.defaultPrevented).toBe(true);
    expect(chat.drafts().map(draft => draft.alt)).toEqual(['shot.png']);
    expect(chat.attachmentError()).toBeNull();

    const sending = fixture.componentInstance.onSubmit({ text: 'What is wrong here?', attachments: chat.drafts() });
    const upload = await nextUpload(http);
    expect((upload.request.body as FormData).get('file')).toBeInstanceOf(File);
    upload.flush({ fileName: 'a1.png', relativePath: 'chat-attachments/a1.png', url: `${UPLOAD}/a1.png` });
    await sending;

    const send = http.expectOne(`${ROUTE}/turns`);
    expect(send.request.body.attachments).toEqual([{ alt: 'shot.png', relativePath: 'chat-attachments/a1.png' }]);
  });

  it('fails the local turn without sending when the image upload is refused', async () => {
    const { fixture, http, root } = await makeFixture();
    const image = new File([new Uint8Array([1])], 'shot.png', { type: 'image/png' });
    const draft = { id: 'd1', file: image, alt: 'shot.png', previewUrl: 'blob:preview' };

    const sending = fixture.componentInstance.onSubmit({ text: 'Look', attachments: [draft] });
    (await nextUpload(http)).flush({ error: 'shot.png is larger than the 5 MB limit for images.' },
      { status: 400, statusText: 'Bad Request' });
    await sending;
    fixture.detectChanges();

    http.expectNone(`${ROUTE}/turns`);
    expect(root.querySelector('[data-testid="orchestrator-conversation"]')?.textContent)
      .toContain('shot.png is larger than the 5 MB limit for images.');
  });

  it('attaches a text file as an explicit context chip with its token estimate and sends its reference', async () => {
    const { fixture, http, root, intake } = await makeFixture();
    const intaking = intake.intake([new File(['hello world!'], 'notes.md', { type: 'text/markdown' })]);
    (await nextUpload(http)).flush({
      fileName: 'b2-notes.md', relativePath: 'chat-attachments/b2-notes.md', url: `${UPLOAD}/b2-notes.md`,
    });
    await intaking;
    fixture.detectChanges();

    const chip = root.querySelector(
      '[data-testid="chat-context-attachment-chat-attachment:demo-project:chat-attachments/b2-notes.md"]');
    expect(chip?.textContent).toContain('notes.md · ~3');

    await fixture.componentInstance.onSubmit({ text: 'Summarise the notes', attachments: [] });
    const send = http.expectOne(`${ROUTE}/turns`);
    expect(send.request.body.attachments).toBeUndefined();
    expect(send.request.body.contextEnvelope.explicitReferences).toEqual([
      expect.objectContaining({ kind: 'chat-attachment', reference: 'chat-attachments/b2-notes.md', projectId: 'demo-project' }),
    ]);
  });

  it('names the file, the reason and the allowed types or limit for each refused file', async () => {
    const { fixture, http, root, chat, intake } = await makeFixture();
    const huge = new File([new Uint8Array(5 * 1024 * 1024 + 1)], 'huge.png', { type: 'image/png' });

    await intake.intake([new File(['GIF89a'], 'anim.gif', { type: 'image/gif' }), huge]);
    fixture.detectChanges();

    http.expectNone(UPLOAD);
    expect(chat.drafts()).toEqual([]);
    const message = root.querySelector('.chat__attachment-error')?.textContent ?? '';
    expect(message).toContain('anim.gif: this file type is not allowed. Attach PNG, JPEG or WebP images, or text files (.txt, .md');
    expect(message).toContain('huge.png is larger than the 5 MB limit for images.');
  });
});
