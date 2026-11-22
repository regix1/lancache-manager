import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { featureTree } from './component-tree.mjs';

/**
 * Xbox games reach the cache under two service ids, `xbox` and `xboxlive`. A game card names its
 * service in a colored badge, and both ids are the same service to the user, so an `xboxlive` card
 * draws the Xbox badge: the same color class and the same "Xbox" label as an `xbox` card.
 *
 * The card that ships renders here with its real classifier and service-name fold; the icons,
 * the expandable shell and the busy hook are stubs at its edges.
 */

const GAME_CARD = 'src/components/features/management/game-detection/GameCard.tsx';

const english = JSON.parse(readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url)));

/** i18next answers a key the locale has no string for with the key itself; the card relies on it. */
const t = (key) => {
  const text = key.split('.').reduce((node, part) => node?.[part], english);
  return typeof text === 'string' ? text : key;
};

const nothing = () => null;

const { Root: GameCard } = await featureTree(GAME_CARD, 'GameCard', {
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
const serviceBadge = (service) => {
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

test('an xboxlive card draws the Xbox badge, class and label alike', () => {
  const xbox = serviceBadge('xbox');
  const xboxlive = serviceBadge('xboxlive');
  assert.ok(xbox.classes.includes('game-card-service-badge--xbox'), xbox.classes.join(' '));
  assert.equal(xbox.label, 'Xbox');
  assert.deepEqual(xboxlive, xbox);
});

/** The text of every badge beside the service badge, read from inside the badge row's span. */
const badgesBesideService = (game) => {
  const markup = renderToStaticMarkup(
    React.createElement(GameCard, {
      game: {
        cache_files_found: 3,
        total_size_bytes: 1024,
        depot_ids: [],
        sample_urls: [],
        datasources: [],
        ...game
      },
      isExpanded: false,
      isAdmin: true,
      diskActionBlocked: false,
      datasourceConfigs: [],
      onToggleDetails: nothing,
      onRemove: nothing
    })
  );
  const rowStart = markup.indexOf('<span class="flex flex-wrap items-center gap-1.5">');
  assert.ok(rowStart >= 0, `no badge row in ${markup}`);
  const row = markup.slice(rowStart);
  return [...row.matchAll(/<span class="(themed-badge[^"]*)"[^>]*>(.*?)<\/span>/g)]
    .filter((match) => !match[1].includes('game-card-service-badge'))
    .map((match) => match[2].replace(/<[^>]*>/g, ''));
};

test('a keyed Blizzard, Riot or Xbox card shows its key alone; Epic and Steam cards show none', () => {
  assert.deepEqual(
    {
      xbox: badgesBesideService({
        game_name: 'Halo',
        service: 'xbox',
        steam_app_id: 0,
        xbox_app_id: '9N1'
      }),
      blizzard: badgesBesideService({
        game_name: 'Overwatch 2',
        service: 'blizzard',
        steam_app_id: 0,
        battle_net_app_id: 'pro'
      }),
      riot: badgesBesideService({
        game_name: 'VALORANT',
        service: 'riot',
        steam_app_id: 0,
        riot_app_id: 'valorant'
      }),
      epic: badgesBesideService({
        game_name: 'Fortnite',
        service: 'epicgames',
        steam_app_id: 0,
        epic_app_id: 'fn'
      }),
      steam: badgesBesideService({ game_name: 'Portal 2', service: 'steam', steam_app_id: 620 })
    },
    {
      xbox: ['9N1'],
      blizzard: ['pro'],
      riot: ['valorant'],
      epic: [],
      steam: [`${t('management.gameDetection.appIdLabel')} 620`]
    }
  );
});

test('other named services keep their own badge', () => {
  assert.deepEqual(serviceBadge('blizzard'), {
    classes: ['themed-badge', 'game-card-service-badge', 'game-card-service-badge--blizzard'],
    label: 'Blizzard'
  });
  assert.deepEqual(serviceBadge('riot'), {
    classes: ['themed-badge', 'game-card-service-badge', 'game-card-service-badge--riot'],
    label: 'Riot'
  });
  assert.deepEqual(serviceBadge('wsus'), {
    classes: ['themed-badge', 'game-card-service-badge', 'game-card-service-badge--named'],
    label: 'Wsus'
  });
});
