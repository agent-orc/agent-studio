// How far the counter is off when the network address changes between days. Assumed visitors, seeded.
import { writeFileSync } from 'node:fs';
import { UseCounter } from './counter.mjs';
let seed = 5596;
const random = () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 2 ** 32; };
const PEOPLE = 1000;
const rows = [];
for (const share of [0, 0.25, 0.5, 1]) {
  const counter = new UseCounter();
  const days = Array.from({ length: PEOPLE }, () => {
    const p = random() < 0.6 ? 0 : 0.5; // 60 % come once, 40 % come on about half of the days
    const set = [0, 1, 2, 3, 4, 5, 6].filter(() => random() < p);
    return set.length ? set : [Math.floor(random() * 7)];
  });
  const changes = days.map(() => random() < share);
  for (let day = 0; day < 7; day++) {
    counter.add(day, 'app', { ip: 'opener', agent: 'opener' });
    days.forEach((set, i) => { if (set.includes(day)) counter.add(day, 'app', { ip: changes[i] ? `${i}-${day}` : `${i}`, agent: 'x' }); });
  }
  const value = counter.read(6);
  rows.push({ addressChangesDaily: share, truePeople: PEOPLE, trueReturning: days.filter(s => s.length > 1).length,
    dailySum: days.reduce((n, s) => n + s.length, 0), countedVisitors: value.visitors - 1, countedReturning: value.returning - 1,
    stateBytesPerVisitor: Math.round(counter.state().length / value.visitors) });
}
writeFileSync(new URL('./simulation.json', import.meta.url), JSON.stringify(rows, null, 2) + '\n');
console.table(rows);
