import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import React from 'react';
import ts from 'typescript';
import { buttonLabeled, elementsIn, withStubs } from './component-tree.mjs';
import {
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { make } from './transpile-module.mjs';

/**
 * With every datasource disabled, no disk-object action can run, and each disabled one says why
 * with the text the capability hook picks for it (`denialMessage`), never the blocked datasource's
 * raw reason (`denialReason`), which is empty when no datasource is enabled. The rule is checked
 * over every component that reads the capability hook, and the "Remove unmapped" button of Game
 * detection is drawn to show what the admin sees.
 */

const HOOK = 'src/hooks/useDiskObjectCapability.ts';
const UNMAPPED = 'src/components/features/management/game-detection/UnmappedServicesList.tsx';
const UNAVAILABLE = 'translated management.capability.diskObjectsUnavailable';

/** The fields a file reads off each `useDiskObjectCapability()` result it holds. */
const capabilityReadsIn = (sourceFile) =>
  collectNodes(
    sourceFile,
    (node) =>
      ts.isCallExpression(node) &&
      ts.isIdentifier(node.expression) &&
      node.expression.text === 'useDiskObjectCapability'
  ).flatMap((call) => {
    const holder = call.parent;
    if (!ts.isVariableDeclaration(holder)) return ['(result used without a name)'];
    if (ts.isObjectBindingPattern(holder.name))
      return holder.name.elements.map((element) => (element.propertyName ?? element.name).text);
    const name = holder.name.text;
    return collectNodes(
      sourceFile,
      (node) =>
        ts.isPropertyAccessExpression(node) &&
        ts.isIdentifier(node.expression) &&
        node.expression.text === name
    ).map((access) => access.name.text);
  });

const consumers = () =>
  sourceFiles()
    .map(({ file, text }) => ({
      shown: normalizePath(path.relative(path.join(repository, 'Web'), file)),
      text
    }))
    .filter(({ shown, text }) => shown !== HOOK && /\buseDiskObjectCapability\(\)/.test(text));

const unmappedListWithNoDatasource = () => {
  const translation = { t: (key) => `translated ${key}` };
  const useDiskObjectCapability = make(HOOK, 'useDiskObjectCapability', {
    useMemo: (compute) => compute(),
    useTranslation: () => translation,
    useConfig: () => ({
      config: { dataSources: [{ name: 'steam', enabled: false, canMapLogicalObjects: false }] }
    })
  });
  const List = make(
    UNMAPPED,
    'UnmappedServicesList',
    withStubs(UNMAPPED, {
      React,
      useTranslation: () => translation,
      useCacheRemovalActive: () => false,
      useDiskObjectCapability
    })
  );
  return List({
    services: [{ service: 'riot', cache_files_found: 3, total_size_bytes: 1024, sample_urls: [] }],
    isAdmin: true,
    diskActionBlocked: false,
    onRemove: () => undefined
  });
};

test('every disabled disk-object action says why with the text the capability hook picks', () => {
  const broken = [];
  const members = consumers();
  assert.ok(members.length > 0, 'no component reads useDiskObjectCapability');
  for (const { shown, text } of members) {
    const reads = capabilityReadsIn(parseSource(shown, text));
    if (reads.includes('denialReason') || !reads.includes('denialMessage'))
      broken.push(`${shown}: reads ${reads.join(', ')} off the capability hook`);
  }

  const tree = unmappedListWithNoDatasource();
  const remove = buttonLabeled(tree, 'translated management.gameDetection.removeUnmapped');
  assert.ok(remove, 'the Remove unmapped button is not drawn');
  const tooltip = elementsIn(tree).find(
    (element) => element.type?.name === 'Tooltip' && element.props.children === remove
  );
  if (!remove.props.disabled || tooltip?.props.content !== UNAVAILABLE)
    broken.push(
      `Remove unmapped with every datasource disabled: disabled=${remove.props.disabled}, ` +
        `its tooltip says ${JSON.stringify(tooltip?.props.content)} (expected ${JSON.stringify(UNAVAILABLE)})`
    );
  assert.deepEqual(broken, [], broken.join('\n'));
});
