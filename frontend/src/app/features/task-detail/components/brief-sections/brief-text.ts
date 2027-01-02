/** One section of a brief: its heading as plain text and the Markdown below it. */
export interface BriefSection { title: string; markdown: string }

// Rounds and the prompt enrichment that the platform appends behind a rule; mirrors `CardBrief.Authored`.
const GENERATED = /\r?\n\r?\n---\r?\n\r?\n## (?:Continuous Session Note - |Prompt enrichment\r?\n)/;

/** The brief without the rounds the platform appended to it. */
export function authoredBrief(markdown: string): string {
  const suffix = GENERATED.exec(markdown);
  return (suffix ? markdown.slice(0, suffix.index) : markdown).trim();
}

export function countWords(markdown: string): number {
  return markdown.split(/\s+/).filter(word => /[\p{L}\p{N}]/u.test(word)).length;
}

/**
 * Splits a brief at its first and second level headings. Deeper headings stay in their section, and a
 * heading inside a code block is text. Link definitions count for the whole brief, so each section gets them.
 */
export function briefSections(markdown: string): BriefSection[] {
  const sections: { title: string; lines: string[] }[] = [{ title: '', lines: [] }];
  const definitions: string[] = [];
  let fence: string | null = null;
  for (const line of markdown.split(/\r?\n/)) {
    const mark = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
    if (mark && !fence) fence = mark[1];
    else if (mark && fence && mark[1].startsWith(fence) && !mark[2].trim()) fence = null;
    else if (!fence) {
      const heading = /^ {0,3}#{1,2}[ \t]+(.+?)[ \t]*#*[ \t]*$/.exec(line);
      if (heading) {
        sections.push({ title: heading[1].replace(/[*`]/g, ''), lines: [] });
        continue;
      }
      if (/^ {0,3}\[[^\]]+\]:\s*\S/.test(line)) {
        definitions.push(line);
        continue;
      }
    }
    sections[sections.length - 1].lines.push(line);
  }
  return sections
    .map(({ title, lines }) => ({ title, markdown: lines.join('\n').trim() }))
    .filter(section => section.title || section.markdown)
    .map(section => definitions.length > 0 && section.markdown
      ? { ...section, markdown: `${section.markdown}\n\n${definitions.join('\n')}` } : section);
}
