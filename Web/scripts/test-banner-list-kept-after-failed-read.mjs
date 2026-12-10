import assert from 'node:assert/strict';
import test from 'node:test';
import {
  ImageCacheContext,
  answer,
  fail,
  mountCard,
  resetAvailableGameImages,
  server
} from './banner-list.mjs';
import { quietConsole } from './component-hooks.mjs';

/**
 * Game cards show the banners the shipped `useAvailableGameImages` says exist. A banner was added, so the image cache
 * is bumped and the list is read again, but that read fails (the server is restarting). The banners already loaded are
 * still on the server, so every card on screen, and a card that mounts after the failure, keeps showing them instead
 * of falling back to the placeholder icon.
 */

const LOADED = { steam: { 10: 1, 20: 5 } };

test('a failed read of the banner list keeps the banners already loaded on every card', async () => {
  resetAvailableGameImages();
  server.requests.length = 0;
  ImageCacheContext.value = 1;
  const cards = [mountCard('A'), mountCard('B')];
  for (const card of cards) card.draw();
  await answer(LOADED);
  for (const card of cards)
    assert.ok(card.draw().has('steam', '20'), `card ${card.name} shows the loaded banner`);

  // A banner was added: the image cache bumps, every card reads the list again, and that read fails.
  ImageCacheContext.value = 2;
  for (const card of cards) card.draw();
  await quietConsole(() => fail(new TypeError('Failed to fetch')));
  cards.push(mountCard('C'));

  const placeholders = cards.filter((card) => !card.draw().has('steam', '20'));
  assert.deepEqual(
    placeholders.map((card) => card.name),
    [],
    `after one failed read of the banner list, these cards show the placeholder icon instead of the banner they had loaded: ${placeholders.map((card) => card.name).join(', ')}`
  );
});
