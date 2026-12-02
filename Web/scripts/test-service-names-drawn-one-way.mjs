import assert from 'node:assert/strict';
import test from 'node:test';
import path from 'node:path';
import ts from 'typescript';
import {
  collectNodes,
  location,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { compileTree, importsOf } from './transpile-module.mjs';

/**
 * Each service shows one display name, built from its key, on every page: the Downloads group
 * rows, the service badges and the Management readers draw "Wsus" and "Epic Games" exactly as the
 * Dashboard and the Downloads filter do. Every place that draws a service name through the label
 * helpers draws `formatServiceLabel` (or `formatDownloadTitle`, which is built on it).
 */

const HELPERS = 'src/utils/serviceDisplayName.ts';
const { formatServiceLabel } = await import(await compileTree(`../${HELPERS}`));

/** The helpers that draw a name. `getServiceFilterKey` and `isBlizzardService` are keys and checks. */
const DRAWS_ONE_NAME = new Set(['formatServiceLabel', 'formatDownloadTitle']);
const NOT_A_NAME = new Set(['getServiceFilterKey', 'isBlizzardService']);

/** Every call, in a shipped Web file, of a name imported from the service label helpers. */
const labelCalls = () => {
  const webSources = sourceFiles().filter(
    ({ file }) => /[\\/]Web[\\/]src[\\/]/.test(file) && !normalizePath(file).endsWith(HELPERS)
  );
  const calls = [];
  for (const { file, text } of webSources) {
    if (!text.includes('serviceDisplayName')) continue;
    const source = parseSource(normalizePath(path.relative(repository, file)), text);
    const imported = new Set(
      importsOf(normalizePath(path.relative(path.join(repository, 'Web'), file)))
        .filter((entry) => entry.from.endsWith('/serviceDisplayName'))
        .map((entry) => entry.local)
    );
    for (const call of collectNodes(
      source,
      (node) =>
        ts.isCallExpression(node) &&
        ts.isIdentifier(node.expression) &&
        imported.has(node.expression.text) &&
        !NOT_A_NAME.has(node.expression.text)
    )) {
      calls.push({ at: location(source, call), helper: call.expression.text });
    }
  }
  return calls;
};

test('every service name drawn through the label helpers reads the same as formatServiceLabel', () => {
  assert.equal(formatServiceLabel('wsus'), 'Wsus');
  assert.equal(formatServiceLabel('epicgames'), 'Epic Games');

  const calls = labelCalls();
  assert.ok(calls.length > 0, 'found at least one place that draws a service name');
  const drawnTwoWays = calls
    .filter(({ helper }) => !DRAWS_ONE_NAME.has(helper))
    .map(
      ({ at, helper }) =>
        `${at} draws a service name with ${helper} ("wsus", "epicgames") where formatServiceLabel draws "Wsus" and "Epic Games"`
    );
  assert.deepEqual(drawnTwoWays, [], drawnTwoWays.join('\n'));
});
