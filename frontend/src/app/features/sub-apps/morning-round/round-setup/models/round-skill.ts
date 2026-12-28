/** One entry of `GET /api/projects/{p}/morning-round/skills`; the shared skill comes first and has no role. */
export interface RoundSkill {
  readonly name: string;
  readonly roleId: string | null;
  readonly version: string;
  readonly changedAtUtc: string | null;
  readonly changedBy: string | null;
  readonly sentence: string;
  readonly rules: readonly string[];
  readonly path: string;
}

/** What a suggestion is about. */
export interface WishSubject {
  /** Heading of the dialog. */
  readonly heading: string;
  /** Label of the text field. */
  readonly question: string;
  /** Title of the card. */
  readonly title: string;
  /** First line of the card: the skill or the role. */
  readonly about: string;
}

export const TRIAL_SENTENCE = 'A trial report comes before the change counts.';

export function skillWish(skill: RoundSkill): WishSubject {
  return {
    heading: `Suggest a change: ${skill.name}`, question: 'What should be different?', title: `Morning round: change the skill ${skill.name}`,
    about: `Skill: ${skill.name} (\`${skill.path}\`, version ${skill.version})`,
  };
}

export function widgetWish(role: { readonly id: string; readonly title: string }, name: string | null): WishSubject {
  const who = name ? `${name}, ${role.title}` : role.title;
  return {
    heading: `Ask for a new widget: ${who}`, question: 'What should the widget show?', title: `Morning round: new widget for ${role.title}`,
    about: `Role: ${who} (\`${role.id}\`)`,
  };
}

export function wishPrompt(subject: WishSubject, text: string): string {
  return `${subject.about}\n\n${text.trim()}\n\n${TRIAL_SENTENCE}\n`;
}
