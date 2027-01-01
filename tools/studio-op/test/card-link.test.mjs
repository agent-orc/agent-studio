import { test } from 'node:test';
import assert from 'node:assert/strict';
import { cardLink } from '../src/card-link.mjs';

test('card links accept a trailing slash and encode the key as one route segment', () => {
  for (const origin of ['https://studio.example.com', 'https://studio.example.com/']) {
    assert.equal(cardLink(origin, 'DEMO-1'), 'https://studio.example.com/#/tasks/DEMO-1');
    assert.equal(cardLink(origin, 'DEMO /#?%ü'), 'https://studio.example.com/#/tasks/DEMO%20%2F%23%3F%25%C3%BC');
    assert.equal(cardLink(origin, null), null);
  }
});
