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
 * A game's banner was replaced, so the image cache is bumped and the banner list is read again to learn the new
 * version each banner's URL is built from. That read fails (the server is restarting). A card that mounts a moment
 * later at the same image cache version must read the list again, or it builds the banner's URL from the old version
 * and the browser keeps showing the old image from its cache.
 */

const LOADED = { steam: { 10: 1, 20: 5 } };
const REPLACED = { steam: { 10: 1, 20: 6 } };

test('a card mounted after a failed banner-list read at a new image cache version shows the replaced banner', async () => {
  resetAvailableGameImages();
  server.requests.length = 0;
  ImageCacheContext.value = 1;
  const card = mountCard('A');
  card.draw();
  await answer(LOADED);
  assert.equal(card.draw().versionOf('steam', '20'), 5, 'the first read loaded the banner');

  // The banner was replaced: the image cache bumps, the list is read again, and that read fails.
  ImageCacheContext.value = 2;
  card.draw();
  await quietConsole(() => fail(new TypeError('Failed to fetch')));

  // A card mounts at the same image cache version, still inside the window a loaded list counts as current.
  const later = mountCard('B');
  later.draw();
  assert.equal(
    server.requests.length,
    1,
    'a card that mounts after the failed read sends no read of the banner list, so the replaced banner keeps the URL of its old image'
  );
  await answer(REPLACED);
  assert.equal(
    later.draw().versionOf('steam', '20'),
    6,
    'the card builds the banner URL from the version before it was replaced'
  );
});
