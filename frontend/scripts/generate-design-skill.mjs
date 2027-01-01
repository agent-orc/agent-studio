import { mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseRules, rulesPath, validateRules } from './design-rules-file.mjs';

const skillPath = new URL('../../.agents/skills/studio-design/SKILL.md', import.meta.url);
const packagePath = new URL('../package.json', import.meta.url);
const regenerate = 'node frontend/scripts/generate-design-skill.mjs';

export function updateDesignSkill(skill, rulesMarkdown) {
  const markers = [...skill.matchAll(/^<!-- (BEGIN|END) GENERATED DESIGN RULES -->(\r?\n|$)/gm)];
  const [begin, end] = markers;
  if (markers.length !== 2 || begin[1] !== 'BEGIN' || end[1] !== 'END') {
    throw new Error('Studio design skill must have one ordered pair of generated rule markers.');
  }

  const rules = parseRules(rulesMarkdown);
  const ruleList = kind => rules.filter(rule => rule.kind === kind).map(rule =>
    `- **${rule.id}** ${rule.statement}${kind === 'hard' ? ` (\`${rule.check}\`)` : ''}`);
  const newline = begin[2];
  const generated = [
    '', '## Hard rules', '', ...ruleList('hard'),
    '', '## Soft rules', '', ...ruleList('soft'), '', '',
  ].join(newline);
  return skill.slice(0, begin.index + begin[0].length) + generated + skill.slice(end.index);
}

export function checkDesignSkill(skill, rulesMarkdown) {
  if (skill !== updateDesignSkill(skill, rulesMarkdown)) {
    throw new Error(`The generated Studio design rules are stale. Run ${regenerate}.`);
  }
}

export function checkDesignSkillFile() {
  checkDesignSkill(readFileSync(skillPath, 'utf8'), readFileSync(rulesPath, 'utf8'));
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    const args = process.argv.slice(2);
    if (args.length === 1 && args[0] === '--check') {
      checkDesignSkillFile();
    } else if (args.length === 0) {
      const { scripts } = JSON.parse(readFileSync(packagePath, 'utf8'));
      const rulesMarkdown = readFileSync(rulesPath, 'utf8');
      const errors = validateRules(rulesMarkdown, scripts);
      if (errors.length) throw new Error(errors.join('\n'));

      const skill = readFileSync(skillPath, 'utf8');
      const updated = updateDesignSkill(skill, rulesMarkdown);
      if (skill !== updated) {
        const scratch = mkdtempSync(fileURLToPath(new URL('.generate-', skillPath)));
        try {
          const output = join(scratch, 'SKILL.md');
          writeFileSync(output, updated);
          renameSync(output, skillPath);
        } finally {
          rmSync(scratch, { recursive: true, force: true });
        }
      }
    } else {
      throw new Error(`Usage: ${regenerate} [--check]`);
    }
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
