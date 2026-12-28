const NUMBERS = ['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten'];

/** "Two" at the start of a sentence, and digits above ten. */
export function numberWord(value: number): string {
  return NUMBERS[value] ?? String(value);
}
