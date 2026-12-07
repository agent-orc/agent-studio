export function read(): string | undefined {
  let never: string | undefined;
  let later: string | undefined;
  later = 'x';
  return never ?? later;
}
