import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import React from 'react';
import ts from 'typescript';
import { ERROR_COLORS, elementsIn, textsIn, withStubs } from './component-tree.mjs';
import {
  attributeOf,
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  tagNameOf
} from './source-contracts.mjs';
import { make } from './transpile-module.mjs';

/**
 * A failure drawn in the shared `Alert` box is read out by a screen reader: the error box carries
 * a live role of its own, so every screen that draws one is heard without a wrapper of its own.
 * Once it does, a wrapper that also announces would read the same failure twice, so no error
 * Alert may sit inside one.
 */

const ALERT = 'src/components/ui/Alert.tsx';
const Alert = make(ALERT, 'Alert', withStubs(ALERT, { React }));

/** Does `element` announce what it holds (a live role or a live region)? */
const announces = (element) =>
  element.props.role === 'alert' ||
  element.props.role === 'status' ||
  ['assertive', 'polite'].includes(element.props['aria-live']);

/** Does the source element `node` announce what it holds? */
const announcesInSource = (sourceFile, node) => {
  const role = attributeOf(sourceFile, node, 'role')?.initializer?.getText(sourceFile);
  return (
    role === '"alert"' ||
    role === '"status"' ||
    attributeOf(sourceFile, node, 'aria-live') !== undefined
  );
};

test('an error Alert is announced to a screen reader, once', () => {
  const wrong = [];
  for (const color of ERROR_COLORS) {
    const drawn = Alert({ color, title: 'Sign-in failed', children: 'the server refused' });
    const live = elementsIn(drawn).filter(announces);
    if (!live.some((element) => textsIn(element).includes('the server refused')))
      wrong.push(
        `${ALERT} draws a color="${color}" box with no live role, so its failure is never read out`
      );
  }
  // Only an Alert that announces itself makes an announcing wrapper a second reading.
  if (wrong.length === 0) {
    let errorAlerts = 0;
    const web = path.join(repository, 'Web');
    for (const { file, text } of sourceFiles().filter((source) => source.file.endsWith('.tsx'))) {
      const relative = normalizePath(path.relative(web, file));
      const sourceFile = parseSource(relative, text);
      for (const node of collectNodes(
        sourceFile,
        (candidate) => tagNameOf(candidate) === 'Alert'
      )) {
        // Every color the call site can pick (`color="error"`, `color={valid ? 'success' : 'error'}`).
        const color = attributeOf(sourceFile, node, 'color')?.initializer;
        const colors =
          color === undefined
            ? []
            : ts.isStringLiteral(color)
              ? [color.text]
              : collectNodes(color, ts.isStringLiteral).map((literal) => literal.text);
        if (!colors.some((name) => ERROR_COLORS.includes(name))) continue;
        errorAlerts += 1;
        const liveParent = ts.findAncestor(
          node.parent,
          (ancestor) => tagNameOf(ancestor) !== null && announcesInSource(sourceFile, ancestor)
        );
        if (liveParent) {
          const line = (at) => sourceFile.getLineAndCharacterOfPosition(at.getStart()).line + 1;
          wrong.push(
            `${relative}:${line(node)} draws an error Alert inside the announcing ${tagNameOf(liveParent)} at :${line(liveParent)}, so the failure is read out twice`
          );
        }
      }
    }
    assert.ok(errorAlerts > 0, 'no error Alert was found, so the wrapper rule checked nothing');
  }
  assert.deepEqual(wrong, [], 'an error Alert is not read out exactly once');
});
