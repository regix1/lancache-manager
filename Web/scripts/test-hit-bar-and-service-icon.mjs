import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { elementsIn, textsIn, withStubs } from './component-tree.mjs';
import { attributesOf, collectNodes } from './source-contracts.mjs';
import { compileTree, make, parseSource } from './transpile-module.mjs';

/**
 * The download rows and the dashboard draw a service's icon and a download's cache-hit share
 * through one shared piece each. A service gets the icon the Retro download row drew before the
 * icon moved out of it. The hit bar hands CSS one runtime value, its fill width, through
 * `--progress-width`, and it announces nothing: a hit share is not progress.
 */

const SERVICE_ICON = 'src/components/common/ServiceIcon.tsx';
const HIT_BAR = 'src/components/common/HitBar.tsx';
const RETRO_ROW = 'src/components/features/downloads/RetroRow.tsx';

const { isBlizzardService } = await import(await compileTree('../src/utils/serviceDisplayName.ts'));

// The icon the Retro row drew for each service, with the theme color it tinted it in.
const retroIcons = [
  { service: 'steam', icon: 'SteamIcon', color: '--theme-steam' },
  { service: 'blizzard-eu', icon: 'BlizzardIcon', color: '--theme-blizzard' },
  { service: 'wsus', icon: 'WsusIcon', color: '--theme-wsus' },
  { service: 'origin', icon: 'EAIcon', color: '--theme-origin' },
  { service: 'some-new-cdn', icon: 'UnknownServiceIcon', color: '--theme-text-secondary' }
];

test('a service gets the icon and tint the Retro download row drew for it', () => {
  const ServiceIcon = make(
    SERVICE_ICON,
    'ServiceIcon',
    withStubs(SERVICE_ICON, { React, isBlizzardService })
  );
  for (const { service, icon, color } of retroIcons) {
    const drawn = ServiceIcon({ service, size: 28 });
    assert.deepEqual(
      { icon: drawn.type.name, size: drawn.props.size, className: drawn.props.className },
      { icon, size: 28, className: `opacity-80 text-[var(${color})]` },
      `the ${service} service`
    );
  }
});

test('the Retro download row draws the shared service icon and keeps no icon chain of its own', () => {
  const row = parseSource(RETRO_ROW, typescript.ScriptKind.TSX);
  assert.deepEqual(attributesOf(row, 'ServiceIcon'), [
    { service: '{data.service}', size: '{28}' },
    { service: '{data.service}', size: '{28}' }
  ]);
  assert.deepEqual(
    collectNodes(
      row,
      (node) =>
        typescript.isVariableDeclaration(node) && node.name.getText(row) === 'getServiceIcon'
    ),
    []
  );
});

test('the hit bar hands CSS only its fill width and announces no progress', () => {
  const HitBar = make(HIT_BAR, 'HitBar', withStubs(HIT_BAR, { React }));
  for (const hitPercent of [0, 37.5, 100]) {
    const label = `${hitPercent}% hit`;
    const tree = HitBar({ hitPercent, label });
    const elements = elementsIn(tree);
    assert.deepEqual(
      elements
        .filter((element) => element.props.style !== undefined)
        .map((element) => ({ className: element.props.className, style: element.props.style })),
      [{ className: 'hit-bar__fill', style: { '--progress-width': `${hitPercent}%` } }],
      `${label}: one styled element, the fill, carrying only its width`
    );
    assert.deepEqual(
      elements.filter((element) => 'role' in element.props || 'aria-valuenow' in element.props),
      [],
      `${label}: the bar announces itself as progress`
    );
    assert.deepEqual(textsIn(tree), [label], `${label}: the caller's text is not drawn beside it`);
  }
});
