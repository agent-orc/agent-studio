export function pick(kind: string): number {
  switch (kind) {
    case 'a':
      let value = 1;
      return value;
    case 'b': {
      const other = 2;
      return other;
    }
    default:
      return 0;
  }
}
