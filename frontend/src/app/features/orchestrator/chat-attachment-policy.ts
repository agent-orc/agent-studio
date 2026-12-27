/**
 * CH-11: what the Orchestrator chat composer accepts as an attachment. Mirrors
 * the backend `OrchestratorChatAttachmentPolicy`, so a file is refused before
 * upload with the message the upload route would answer.
 */
export const CHAT_IMAGE_MAX_BYTES = 5 * 1024 * 1024;
export const CHAT_TEXT_MAX_BYTES = 200 * 1024;
const CHAT_TEXT_EXTENSIONS: readonly string[] = [
  '.txt', '.md', '.json', '.yaml', '.yml', '.csv', '.log', '.xml',
  '.diff', '.patch', '.ts', '.js', '.cs', '.py', '.sh', '.sql',
];
const IMAGE_EXTENSIONS: readonly string[] = ['.png', '.jpg', '.jpeg', '.webp'];
const IMAGE_TYPES: readonly string[] = ['image/png', 'image/jpeg', 'image/webp'];

/** The file picker's `accept` list. */
export const CHAT_ATTACHMENT_ACCEPT = [...IMAGE_TYPES, ...IMAGE_EXTENSIONS, ...CHAT_TEXT_EXTENSIONS].join(',');

const ALLOWED_TYPES_TEXT = `PNG, JPEG or WebP images, or text files (${CHAT_TEXT_EXTENSIONS.join(', ')})`;

/**
 * What this chat can take right now. Images reach the model only through a
 * Codex turn on this Studio host (`codex exec --image`); a remote runner turn
 * carries the prompt alone. Text files become context sources, which every
 * route resolves, so they only need a project.
 */
export interface ChatAttachmentCapability {
  allowed: boolean;
  images: boolean;
  /** Why images are off, named in the refusal of a picked image. */
  imageReason: string | null;
}

export function chatAttachmentCapability(input: {
  project: string | null;
  cliType: string | null;
  executionKind: string | null | undefined;
}): ChatAttachmentCapability {
  if (!input.project) return { allowed: false, images: false, imageReason: 'no project is open' };
  if (input.executionKind === 'remote') {
    return { allowed: true, images: false, imageReason: 'this project\'s chat runs on a remote runner, which takes no images' };
  }
  if ((input.cliType || 'codex').toLowerCase() !== 'codex') {
    return { allowed: true, images: false, imageReason: 'images reach the chat only through a Codex model' };
  }
  return { allowed: true, images: true, imageReason: null };
}

export type ChatAttachmentClass =
  | { kind: 'image' }
  | { kind: 'text' }
  | { kind: 'rejected'; message: string };

/** Classify one picked, pasted or dropped file; a refusal names the file, the reason and the allowed types or the limit. */
export function classifyChatAttachment(
  file: Pick<File, 'name' | 'type' | 'size'>,
  capability: ChatAttachmentCapability,
): ChatAttachmentClass {
  const name = file.name.trim() || 'The file';
  const dot = file.name.lastIndexOf('.');
  const extension = dot >= 0 ? file.name.slice(dot).toLowerCase() : '';
  const image = IMAGE_EXTENSIONS.includes(extension)
    || (extension === '' && IMAGE_TYPES.includes(file.type.toLowerCase()));
  if (image) {
    if (file.size > CHAT_IMAGE_MAX_BYTES) return rejected(`${name} is larger than the 5 MB limit for images.`);
    if (!capability.images) return rejected(`${name}: ${capability.imageReason}. Attach a text file instead.`);
    return { kind: 'image' };
  }
  if (CHAT_TEXT_EXTENSIONS.includes(extension)) {
    return file.size > CHAT_TEXT_MAX_BYTES
      ? rejected(`${name} is larger than the 200 KB limit for text files.`)
      : { kind: 'text' };
  }
  return rejected(`${name}: this file type is not allowed. Attach ${ALLOWED_TYPES_TEXT}.`);
}

/** The context budget's estimate: four characters per token. */
export function estimateTextTokens(text: string): number {
  return Math.max(1, Math.ceil(text.length / 4));
}

function rejected(message: string): ChatAttachmentClass {
  return { kind: 'rejected', message };
}

/** The text a message carries: an images-only message still needs one for the turn. */
export function chatMessageText(text: string, imageCount: number): string {
  return text.trim() || (imageCount > 0 ? 'See the attached image.' : '');
}
