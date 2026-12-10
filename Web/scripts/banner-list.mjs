import assert from 'node:assert/strict';
import { createComponent, reactUrl, turn } from './component-hooks.mjs';
import { compileToUrl, moduleUrl } from './transpile-module.mjs';

/**
 * The shipped `useAvailableGameImages` on a stand-in image cache version and a banner-list server whose requests are
 * held until the test answers them. Moved from `test-banner-list-reaches-every-card.mjs`; `fail` was added beside
 * `answer` for a request that fails.
 */

// The image cache version the cards read; the test bumps its `value` as the provider would.
const imageCacheUrl = moduleUrl('export const ImageCacheContext = { value: 0 };');
export const { ImageCacheContext } = await import(imageCacheUrl);
const apiStubUrl = moduleUrl(`
export const server = { requests: [] };
export default {
  getAvailableGameImages: () =>
    new Promise((resolve, reject) => server.requests.push({ resolve, reject }))
};
`);
export const { server } = await import(apiStubUrl);
export const { useAvailableGameImages, resetAvailableGameImages } = await import(
  await compileToUrl('../src/hooks/useAvailableGameImages.ts', {
    react: reactUrl,
    '@components/common/ImageCacheContext': imageCacheUrl,
    '@services/api.service': apiStubUrl
  })
);

/** One mounted game card: each draw renders it and runs its effects. */
export const mountCard = (name) => {
  const component = createComponent();
  return {
    name,
    draw: () => component.render(() => useAvailableGameImages())
  };
};

/** Settles every held banner-list request with `settle` and lets their continuations run. */
const settleRequests = async (settle) => {
  assert.ok(server.requests.length > 0, 'no banner-list request was sent');
  for (const request of server.requests.splice(0)) settle(request);
  for (let pass = 0; pass < 4; pass += 1) await turn();
};

/** Answers every held banner-list request with `list` and lets their continuations run. */
export const answer = (list) => settleRequests((request) => request.resolve(list));

/** Fails every held banner-list request with `error`, as a server that is restarting does. */
export const fail = (error) => settleRequests((request) => request.reject(error));
