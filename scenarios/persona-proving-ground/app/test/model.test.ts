import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { readRegister } from '../src/model.ts';
import { sample } from './support/sample.ts';

test('The reading register survives a JSON round trip', () => {
  const register = sample();
  assert.deepEqual(readRegister(JSON.parse(JSON.stringify(register))), register);
});

test('A register can start with its reader directory and no books', () => {
  const register = sample();
  register.books = [];
  assert.deepEqual(readRegister(register), register);
});

test('Reader ids identify a single person', () => {
  const register = sample();
  register.readers.push(register.readers[0]);
  assert.throws(() => readRegister(register), /distinct id/);
});

test('Every reading slip has a registered reader', () => {
  const register = sample();
  register.books[0].reader = 'retired';
  assert.throws(() => readRegister(register), /Unknown reader/);
});

test('Each slip has its own id', () => {
  const register = sample();
  register.books.push(register.books[0]);
  assert.throws(() => readRegister(register), /distinct id/);
});

test('The register requires an offset on dated slips', () => {
  const register = sample();
  register.books[0].recorded = '2026-01-01T07:00';
  assert.throws(() => readRegister(register), /offset/);
});

test('Blank collection components are rejected when loading a register', () => {
  const register = sample();
  register.books[0].folder = 'coast//rocks';
  assert.throws(() => readRegister(register), /collection/);
});
