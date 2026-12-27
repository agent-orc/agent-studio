import { describe, expect, it } from 'vitest';
import {
  CHAT_IMAGE_MAX_BYTES, CHAT_TEXT_MAX_BYTES, chatAttachmentCapability, chatMessageText, classifyChatAttachment,
  estimateTextTokens,
} from './chat-attachment-policy';

const LOCAL_CODEX = chatAttachmentCapability({ project: 'demo', cliType: 'codex', executionKind: 'local' });

function file(name: string, type: string, size: number) {
  return { name, type, size };
}

describe('chat attachment policy (CH-11)', () => {
  it('accepts PNG, JPEG and WebP images up to 5 MB, and a pasted image without a file extension', () => {
    for (const name of ['shot.png', 'photo.jpg', 'photo.JPEG', 'frame.webp']) {
      expect(classifyChatAttachment(file(name, '', CHAT_IMAGE_MAX_BYTES), LOCAL_CODEX)).toEqual({ kind: 'image' });
    }
    expect(classifyChatAttachment(file('image', 'image/png', 10), LOCAL_CODEX)).toEqual({ kind: 'image' });
  });

  it('accepts text files up to 200 KB', () => {
    expect(classifyChatAttachment(file('notes.md', 'text/markdown', CHAT_TEXT_MAX_BYTES), LOCAL_CODEX))
      .toEqual({ kind: 'text' });
  });

  it('names the file, the reason and the allowed types for a type that is not allowed', () => {
    expect(classifyChatAttachment(file('anim.gif', 'image/gif', 10), LOCAL_CODEX)).toEqual({
      kind: 'rejected',
      message: 'anim.gif: this file type is not allowed. Attach PNG, JPEG or WebP images, or text files '
        + '(.txt, .md, .json, .yaml, .yml, .csv, .log, .xml, .diff, .patch, .ts, .js, .cs, .py, .sh, .sql).',
    });
  });

  it('names the file, the reason and the limit for an oversized image or text file', () => {
    expect(classifyChatAttachment(file('huge.png', 'image/png', CHAT_IMAGE_MAX_BYTES + 1), LOCAL_CODEX)).toEqual({
      kind: 'rejected', message: 'huge.png is larger than the 5 MB limit for images.',
    });
    expect(classifyChatAttachment(file('server.log', 'text/plain', CHAT_TEXT_MAX_BYTES + 1), LOCAL_CODEX)).toEqual({
      kind: 'rejected', message: 'server.log is larger than the 200 KB limit for text files.',
    });
  });

  it('offers images only for a Codex turn on this host and text files for every project chat', () => {
    expect(chatAttachmentCapability({ project: null, cliType: 'codex', executionKind: 'local' }).allowed).toBe(false);
    expect(chatAttachmentCapability({ project: 'demo', cliType: '', executionKind: null }))
      .toEqual({ allowed: true, images: true, imageReason: null });
    const remote = chatAttachmentCapability({ project: 'demo', cliType: 'codex', executionKind: 'remote' });
    expect(remote).toMatchObject({ allowed: true, images: false });
    expect(classifyChatAttachment(file('shot.png', 'image/png', 10), remote)).toEqual({
      kind: 'rejected',
      message: 'shot.png: this project\'s chat runs on a remote runner, which takes no images. Attach a text file instead.',
    });
    expect(classifyChatAttachment(file('notes.md', '', 10), remote)).toEqual({ kind: 'text' });
  });

  it('estimates four characters per token and gives an images-only message its text', () => {
    expect(estimateTextTokens('a'.repeat(4_001))).toBe(1_001);
    expect(chatMessageText('  ', 1)).toBe('See the attached image.');
    expect(chatMessageText('  ', 0)).toBe('');
    expect(chatMessageText(' Look ', 1)).toBe('Look');
  });
});
