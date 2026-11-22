import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import { compileToUrl, moduleUrl, ordersOf } from './transpile-module.mjs';

/**
 * Every game card asks the shipped `useAvailableGameImages` which banners exist. When the image
 * cache is bumped (a banner was added), the cards on screen and any card that mounts in the same
 * commit must all end up with the new list once its one request answers, whichever card's effect
 * runs first. Each card runs on its own hook store; the banner-list request is held until the test
 * answers it.
 */

// The image cache version the cards read; the test bumps its `value` as the provider would.
const imageCacheUrl = moduleUrl('export const ImageCacheContext = { value: 0 };');
const { ImageCacheContext } = await import(imageCacheUrl);
const apiStubUrl = moduleUrl(`
export const server = { requests: [] };
export default {
  getAvailableGameImages: () => new Promise((resolve) => server.requests.push(resolve))
};
`);
const { server } = await import(apiStubUrl);
const { useAvailableGameImages, resetAvailableGameImages } = await import(
  await compileToUrl('../src/hooks/useAvailableGameImages.ts', {
    react: reactUrl,
    '@components/common/ImageCacheContext': imageCacheUrl,
    '@services/api.service': apiStubUrl
  })
);

const OLD_LIST = { steam: { 10: 1 } };
const NEW_LIST = { steam: { 10: 1, 20: 5 } };

/** One mounted game card: each draw renders it and runs its effects. */
const mountCard = (name) => {
  const component = createComponent();
  return {
    name,
    draw: () => component.render(() => useAvailableGameImages())
  };
};

/** Answers every held banner-list request with `list` and lets their continuations run. */
const answer = async (list) => {
  assert.ok(server.requests.length > 0, 'no banner-list request was sent');
  for (const resolve of server.requests.splice(0)) resolve(list);
  for (let pass = 0; pass < 4; pass += 1) await turn();
};

test('a banner list fetched after an image-cache bump reaches every card, whichever card asks first', async () => {
  const wrong = [];
  for (const order of ordersOf(['A', 'B', 'C'])) {
    resetAvailableGameImages();
    server.requests.length = 0;
    ImageCacheContext.value = 1;
    const cards = { A: mountCard('A'), B: mountCard('B') };
    cards.A.draw();
    cards.B.draw();
    await answer(OLD_LIST);
    cards.A.draw();
    cards.B.draw();

    // A banner was added: the image cache bumps, and card C mounts in the same commit.
    ImageCacheContext.value = 2;
    cards.C = mountCard('C');
    for (const name of order) cards[name].draw();
    await answer(NEW_LIST);

    const stale = order.filter((name) => !cards[name].draw().has('steam', '20'));
    if (stale.length > 0)
      wrong.push(
        `effects in the order ${order.join(', ')}: card ${stale.join(' and ')} still show the old banner list after the new one arrived`
      );
  }
  assert.deepEqual(wrong, [], `a card kept the old banner list: ${wrong.join('; ')}`);
});
