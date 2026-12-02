import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import postcss from 'postcss';
import { cssFiles, repository } from './source-contracts.mjs';

/**
 * A reader who asks the system for reduced motion sees no dropdown entrance or flourish move. Every
 * rule of the dropdown stylesheet that runs a keyframe animation is stopped by an
 * `@media (prefers-reduced-motion: reduce)` rule of the app's stylesheets that names the same
 * selector and sets its animation to `none`, as the dropdown panels' own opt-out does.
 */

const STYLES = path.join(repository, 'Web', 'src', 'styles');
const DROPDOWNS = path.join(STYLES, 'components', 'dropdowns.css');

const reducedMotion = (rule) => {
  for (let parent = rule.parent; parent; parent = parent.parent)
    if (
      parent.type === 'atrule' &&
      parent.name === 'media' &&
      /prefers-reduced-motion:\s*reduce/.test(parent.params)
    )
      return true;
  return false;
};

const animationOf = (rule) =>
  rule.nodes
    .filter(
      (node) =>
        node.type === 'decl' && (node.prop === 'animation' || node.prop === 'animation-name')
    )
    .map((node) => node.value.replace(/\s*!important$/, '').trim());

test('every animated rule of the dropdown stylesheet stops under reduced motion', () => {
  const stopped = new Set();
  for (const file of cssFiles(STYLES)) {
    postcss.parse(readFileSync(file, 'utf8')).walkRules((rule) => {
      if (reducedMotion(rule) && animationOf(rule).includes('none'))
        for (const selector of rule.selectors) stopped.add(selector);
    });
  }

  const animated = [];
  postcss.parse(readFileSync(DROPDOWNS, 'utf8')).walkRules((rule) => {
    if (rule.parent?.type === 'atrule' && rule.parent.name.endsWith('keyframes')) return;
    if (reducedMotion(rule)) return;
    if (animationOf(rule).some((value) => value !== 'none'))
      for (const selector of rule.selectors)
        animated.push({ selector, line: rule.source.start.line });
  });

  assert.ok(
    animated.length > 0,
    'the dropdown stylesheet runs no animation, so this check reads nothing'
  );
  const moving = animated
    .filter(({ selector }) => !stopped.has(selector))
    .map(({ selector, line }) => `${selector} (line ${line})`);
  assert.deepEqual(moving, [], `still animated under reduced motion: ${moving.join(', ')}`);
});
