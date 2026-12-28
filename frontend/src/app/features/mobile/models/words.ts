const NUMBERS = ['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten'];

/** "Two", and digits above ten. */
export function numberWord(value: number): string {
  return NUMBERS[value] ?? String(value);
}

/** "Build, Run and Learn" */
export function joinWords(words: readonly string[]): string {
  return words.length < 2 ? words[0] ?? '' : `${words.slice(0, -1).join(', ')} and ${words[words.length - 1]}`;
}
