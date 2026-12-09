import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { scanPins } from './check-pins.mjs';

test('workflow pins reject mutable actions and images, including matrix and service values', () => {
  const root = mkdtempSync(join(tmpdir(), 'posture-pins-'));
  try {
    mkdirSync(join(root, '.github/workflows'), { recursive: true });
    const path = '.github/workflows/test.yml';
    const sha = 'a'.repeat(40);
    const digest = 'b'.repeat(64);
    writeFileSync(join(root, path), `
jobs:
  call:
    uses: fixture/automation/.github/workflows/check.yml@main
  scan:
    strategy:
      matrix:
        image:
          - alpine@sha256:${digest}
          - alpine:latest
    container:
      image: \${{ matrix.image }}
    services:
      db:
        image: postgres:17
    steps:
      - uses: 'fixture/action@v4'
      - uses: fixture/action@${sha}
      - uses: ./.github/actions/local
      - uses: docker://alpine:latest
`);
    const findings = scanPins(root, [path]);
    assert.deepEqual(findings.map(finding => finding.split(': ')[1]), [
      'call', 'scan.container', 'scan.services.db', 'scan.steps[0]', 'scan.steps[3]',
    ]);
  } finally {
    rmSync(root, { force: true, recursive: true });
  }
});

test('Dockerfile base and external image pins allow internal stages', () => {
  const root = mkdtempSync(join(tmpdir(), 'posture-images-'));
  try {
    const path = 'Dockerfile';
    writeFileSync(join(root, path), `
FROM --platform=\$BUILDPLATFORM alpine@sha256:${'b'.repeat(64)} AS build
FROM scratch
COPY --from=build /out /out
COPY --from=alpine:latest /out /out
FROM alpine:latest
`);
    assert.deepEqual(scanPins(root, [path]), [
      'Dockerfile: line 5: external image must use a SHA-256 digest',
      'Dockerfile: line 6: FROM must use a SHA-256 digest',
    ]);
  } finally {
    rmSync(root, { force: true, recursive: true });
  }
});
