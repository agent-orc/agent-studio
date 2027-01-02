import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { parseTemplate } from '@angular/compiler';

const root = new URL('../src/app/features/task-detail/', import.meta.url);

test('task header children are registered once and stay in slot order', () => {
  const template = readFileSync(new URL('task-detail.html', root), 'utf8');
  const registry = readFileSync(new URL('task-header-slots.ts', root), 'utf8');
  const registered = [...registry.matchAll(/^  '(app-[\w-]+|detail__review-budget)',?$/gm)]
    .map(match => match[1]);
  const parsed = parseTemplate(template, 'task-detail.html');
  assert.equal(parsed.errors, null, 'task-detail template must parse');
  const layout = parsed.nodes.find(node => node.name === 'app-related-layout');
  const detail = (layout?.children ?? parsed.nodes).find(node => node.name === 'div'
    && node.attributes?.some(attribute => attribute.name === 'class' && attribute.value === 'detail'));
  assert.ok(detail, 'task detail root must exist');
  const branch = detail.children.flatMap(node => node.branches ?? [])
    .find(node => node.children.some(child => child.name === 'app-pane-tabs'));
  assert.ok(branch, 'the normal card must have one tab row');
  const panel = branch.children.find(node => node.name === 'div' && node.attributes.some(
    attribute => attribute.name === 'class' && attribute.value === 'detail__content'));
  assert.ok(panel, 'task detail scroll region must exist');
  function slots(nodes) {
    return nodes.flatMap(node => {
      if (node.name) {
        const marker = node.attributes?.find(attribute => attribute.name === 'class')?.value;
        return [marker?.split(/\s+/).includes('detail__review-budget')
          ? 'detail__review-budget' : node.name];
      }
      if (node.branches) return node.branches.flatMap(branch => slots(branch.children));
      if (node.children) return slots(node.children);
      return [];
    });
  }
  const rendered = slots([...detail.children.filter(node => node.name === 'app-task-header'),
    ...branch.children.filter(node => node !== panel)]);

  assert.ok(registered.length > 0, 'slot registry must contain task header slots');
  assert.equal(new Set(registered).size, registered.length, 'registry contains duplicate slots');
  assert.deepEqual(rendered, registered,
    'register each child above the panes in its actual order');
});
