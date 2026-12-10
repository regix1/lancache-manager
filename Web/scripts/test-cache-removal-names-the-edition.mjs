import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { featureTree } from './component-tree.mjs';
import { translator } from './transpile-module.mjs';

/**
 * Two Xbox editions share the title "Halo", and the Game Cache list shows one card for each. Clicking
 * Remove on either card opens the cache removal dialog, and the dialog must say which edition it will
 * remove: the two dialogs cannot read the same, or the person cannot tell what Confirm deletes. The
 * shipped dialog is drawn once for each edition with the English strings, and every line it shows is
 * compared.
 */

const MODAL = 'src/components/modals/cache/CacheRemovalModal.tsx';
const translate = translator('en');

/** Every string the drawn tree shows; class names and colors are styling, not text. */
const screenText = (node) => {
  if (Array.isArray(node)) return node.flatMap(screenText);
  if (typeof node === 'string') return [node];
  if (!React.isValidElement(node)) return [];
  return Object.entries(node.props)
    .filter(([name]) => name !== 'className' && name !== 'color')
    .flatMap(([, value]) => screenText(value));
};

/** A detection card of the Halo edition `gameKey`. */
const edition = (gameKey, bytes) => ({
  steam_app_id: 0,
  game_name: 'Halo',
  xbox_app_id: gameKey,
  service: 'xbox',
  cache_files_found: 3,
  total_size_bytes: bytes,
  depot_ids: [],
  sample_urls: [],
  datasources: ['default']
});

const dialogText = async (game) => {
  const { hooks, draw } = hookStore();
  const { Root, draw: drawTree } = await featureTree(MODAL, 'CacheRemovalModal', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t: translate }),
    useHeldValue: (value) => value,
    formatBytes: (bytes) => `${bytes} B`,
    formatCount: (count) => String(count),
    formatPercent: (value) => `${value}%`
  });
  const tree = draw(() =>
    drawTree(
      Root({
        target: { type: 'game', data: game },
        onClose: () => undefined,
        onConfirm: () => undefined,
        fileBytes: null,
        confirming: false,
        error: null
      })
    )
  );
  return screenText(tree).join('\n');
};

test('the cache removal dialog tells apart two editions that share a title', async () => {
  const first = await dialogText(edition('9N1', 1000));
  const second = await dialogText(edition('9N2', 1000));
  assert.ok(first.includes('Halo'), `the dialog does not name the game at all:\n${first}`);
  assert.notEqual(
    first,
    second,
    `the dialogs for the editions 9N1 and 9N2 read the same, so the person cannot tell which one Confirm removes:\n${first}`
  );
});
