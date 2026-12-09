// Deleting a variable is a syntax error in a TypeScript module, so both parsers stop first.
let doomed = 1;
delete doomed;
export const kept = doomed;
