#!/usr/bin/env node
/**
 * Generates a start test for every standalone @Component under src/app/ that
 * has no sibling .spec.ts: configure TestBed with provideHttpClient + Testing
 * + provideRouter, createComponent, detectChanges.
 *
 * A failed creation or a failed first render fails the test (AGT-5524).
 * Required signal inputs (`input.required<...>()`) of a simple type get a
 * value. Every other required input is seeded with `undefined` and a comment
 * that names its type; replace it by hand when the generated test fails.
 *
 * Skips files that already have a .spec.ts and never overwrites one.
 */
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { dirname, basename } from 'node:path';
import { execSync } from 'node:child_process';

const root = 'src/app';
const lines = execSync(`git ls-files ${root}`, { encoding: 'utf8' })
  .split('\n')
  .filter(Boolean)
  .filter(f => f.endsWith('.ts'))
  .filter(f => !f.endsWith('.spec.ts'))
  .filter(f => !f.endsWith('.d.ts'));

let generated = 0;
let skipped = 0;
const errors = [];

for (const file of lines) {
  try {
    const raw = readFileSync(file, 'utf8');
    if (!/@Component\s*\(/.test(raw)) continue;
    const specPath = file.replace(/\.ts$/, '.spec.ts');
    if (existsSync(specPath)) { skipped++; continue; }

    const className = (raw.match(/export\s+class\s+(\w+)\s+/) || [])[1];
    if (!className) { skipped++; continue; }

    const required = collectRequiredInputs(raw);

    const eol = raw.includes('\r\n') ? '\r\n' : '\n';
    const baseName = basename(file).replace(/\.ts$/, '');

    const setInputLines = required.map(({ name, type }) => {
      const seed = seedFor(type);
      return `    fixture.componentRef.setInput('${name}', ${seed ?? 'undefined'});`
        + (seed === null ? ` // Replace: ${type}` : '');
    });

    const body = [
      `import { describe, expect, it } from 'vitest';`,
      `import { TestBed } from '@angular/core/testing';`,
      `import { provideHttpClient } from '@angular/common/http';`,
      `import { provideHttpClientTesting } from '@angular/common/http/testing';`,
      `import { provideRouter } from '@angular/router';`,
      `import { provideZonelessChangeDetection } from '@angular/core';`,
      `import { ${className} } from './${baseName}';`,
      ``,
      `/**`,
      ` * Generated start test: creates the component and renders it once. A failed`,
      ` * creation or a failed first render fails the test. Stub missing providers and`,
      ` * seed required inputs in this file.`,
      ` */`,
      `describe('${className} (smoke)', () => {`,
      `  it('compiles + instantiates without throwing', async () => {`,
      `    await TestBed.configureTestingModule({`,
      `      imports: [${className}],`,
      `      providers: [`,
      `        provideZonelessChangeDetection(),`,
      `        provideHttpClient(),`,
      `        provideHttpClientTesting(),`,
      `        provideRouter([]),`,
      `      ],`,
      `    }).compileComponents();`,
      `    const fixture = TestBed.createComponent(${className});`,
      ...setInputLines,
      `    fixture.detectChanges();`,
      `    expect(fixture.componentInstance).toBeTruthy();`,
      `  });`,
      `});`,
      ``,
    ].join(eol);

    writeFileSync(specPath, body);
    generated++;
    console.log(`OK   ${specPath}`);
  } catch (e) {
    errors.push({ file, message: e.message });
    console.error(`FAIL ${file}  ${e.message}`);
  }
}

console.log(`\nSummary: ${generated} generated, ${skipped} skipped (already had spec or no class), ${errors.length} failed`);
if (errors.length > 0) process.exit(1);

function collectRequiredInputs(src) {
  // Look for properties using `input.required<...>(...)` (signal API).
  const re = /^\s*(?:readonly\s+)?(\w+)\s*=\s*input\.required\s*<([^()]*)>\s*\(/gm;
  return [...src.matchAll(re)].map(([, name, type]) => ({ name, type: type.replace(/\s+/g, ' ').trim() }));
}

/** A literal for a simple input type, or null when only a person can choose one. */
function seedFor(type) {
  if (type === 'string') return `'demo'`;
  if (type === 'number') return '0';
  if (type === 'boolean') return 'false';
  if (/^(readonly )?[\w.]+\[\]$/.test(type)) return '[]';
  return null;
}
