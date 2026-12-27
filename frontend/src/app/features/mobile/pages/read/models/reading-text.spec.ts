import { describe, expect, it } from 'vitest';
import { escapeMarkdown, firstSentence, plainText, shortBlocks } from './reading-text';

describe('reading text', () => {
  it('removes Markdown marks and tags and keeps names with underscores', () => {
    expect(plainText('## The **phone** [view](x.md) shows `four`\n- <b>pages</b> of file_name_x')).toBe(
      'The phone view shows four pages of file_name_x');
    expect(plainText(null)).toBe('');
  });

  it('ends a sentence only where one ends', () => {
    expect(firstSentence('On 9. August the team, e.g. Quinn, moved. Then it stopped.')).toBe('On 9. August the team, e.g. Quinn, moved.');
  });

  it('turns a summary into headings and paragraphs of at most two sentences', () => {
    expect(shortBlocks('## Goal\nOne thing. Two things. Three things.\n\n- First point\n- Second point')).toEqual([
      { kind: 'heading', text: 'Goal' },
      { kind: 'paragraph', text: 'One thing. Two things.' },
      { kind: 'paragraph', text: 'Three things.' },
      { kind: 'paragraph', text: 'First point' },
      { kind: 'paragraph', text: 'Second point' },
    ]);
  });

  it('escapes text so that Markdown shows it as written', () => {
    expect(escapeMarkdown('1. [x] | a')).toBe('\\[x\\] \\| a');
    expect(escapeMarkdown('2026. A year')).toContain('A year');
  });
});
