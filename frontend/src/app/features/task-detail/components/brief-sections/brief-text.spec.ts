import { describe, expect, it } from 'vitest';
import { authoredBrief, briefSections, countWords } from './brief-text';

describe('brief text', () => {
  it('splits at headings of the first two levels and keeps deeper ones in their section', () => {
    expect(briefSections('Intro\n\n## Goal\n\nOne page.\n\n## Do\n\n### First\n\n1. A\n   - B')).toEqual([
      { title: '', markdown: 'Intro' },
      { title: 'Goal', markdown: 'One page.' },
      { title: 'Do', markdown: '### First\n\n1. A\n   - B' },
    ]);
  });

  it('leaves a heading inside a code block in the text', () => {
    expect(briefSections('## Do\n\n````\n```\n## Not a section\n```\n````\n\nText')).toHaveLength(1);
  });

  it('gives each section the link definitions of the brief', () => {
    const [goal] = briefSections('## Goal\n\nSee [the page][1].\n\n## Notes\n\n[1]: https://example.test');
    expect(goal.markdown).toBe('See [the page][1].\n\n[1]: https://example.test');
  });

  it('leaves out the rounds the platform appended', () => {
    expect(authoredBrief('## Goal\n\nOne page.\n\n---\n\n## Continuous Session Note - 2026-12-28 04:33\n\nFix it.\n'))
      .toBe('## Goal\n\nOne page.');
  });

  it('counts words and not marks', () => {
    expect(countWords('## Goal\n\n- One **page** | --- |')).toBe(3);
  });
});
