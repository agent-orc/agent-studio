import { readFileSync } from 'node:fs';
import { readRegister } from '../../src/model.ts';
import { Shelf } from '../../src/shelf.ts';

export function sample() {
  const file = new URL('../../data/register.json', import.meta.url);
  return readRegister(JSON.parse(readFileSync(file, 'utf8')));
}

export function shelf() {
  return new Shelf(sample());
}
