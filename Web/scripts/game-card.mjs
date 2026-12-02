import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { featureTree } from './component-tree.mjs';

/**
 * The Game Detection card that ships, rendered with its real classifier and service-name fold;
 * the icons, the expandable shell and the busy hook are stubs at its edges.
 */

const GAME_CARD = 'src/components/features/management/game-detection/GameCard.tsx';

const english = JSON.parse(readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url)));

/** i18next answers a key the locale has no string for with the key itself; the card relies on it. */
export const t = (key) => {
  const text = key.split('.').reduce((node, part) => node?.[part], english);
  return typeof text === 'string' ? text : key;
};

export const nothing = () => null;

export const { Root: GameCard } = await featureTree(GAME_CARD, 'GameCard', {
  React,
  useTranslation: () => ({ t }),
  formatBytes: String,
  formatCount: String,
  ExpandableItemCard: ({ subtitle }) => React.createElement('div', null, subtitle),
  Badge: ({ variant, children }) =>
    React.createElement('span', { className: `themed-badge themed-badge--${variant}` }, children),
  useIsEntityBusy: () => false
});

const namedGame = (service) => ({
  steam_app_id: 0,
  game_name: 'Halo',
  service,
  xbox_app_id: '9N1',
  cache_files_found: 3,
  total_size_bytes: 1024,
  depot_ids: [],
  sample_urls: [],
  datasources: []
});

/** The class list and text of the card's service badge. */
export const serviceBadge = (service) => {
  const markup = renderToStaticMarkup(
    React.createElement(GameCard, {
      game: namedGame(service),
      isExpanded: false,
      isAdmin: true,
      diskActionBlocked: false,
      datasourceConfigs: [],
      onToggleDetails: nothing,
      onRemove: nothing
    })
  );
  const match = markup.match(/<span class="([^"]*game-card-service-badge[^"]*)">([^<]*)<\/span>/);
  assert.ok(match, `no service badge in ${markup}`);
  return { classes: match[1].split(/\s+/), label: match[2] };
};
