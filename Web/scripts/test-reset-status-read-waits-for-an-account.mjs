import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { mountImageCache } from './reset-readers.mjs';

/**
 * Every page load asks whether a database reset is running (`GET /api/database/reset-status`), and
 * only account holders may ask. A guest, a signed-out visitor, or a page whose sign-in check has not
 * answered yet sends no such read, so no window gets a 403 on each load; a page that turns out to be
 * an account holder's sends it once it knows.
 */

const RESET_STATUS = '/api/database/reset-status';

test('the reset-status read waits for an account holder', async () => {
  const wrong = [];
  for (const [who, auth] of [
    ['a guest', { authMode: 'guest', isLoading: false }],
    ['a signed-out visitor', { authMode: 'unauthenticated', isLoading: false }],
    ['a page whose sign-in check is still out', { authMode: 'unauthenticated', isLoading: true }]
  ]) {
    const page = mountImageCache(auth);
    page.version();
    await turns(3);
    page.version();
    const reads = page.requested.filter((url) => url === RESET_STATUS).length;
    if (reads > 0) wrong.push(`${who} sent ${reads} reset-status read(s)`);
  }

  const session = { authMode: 'unauthenticated', isLoading: true };
  const page = mountImageCache(session);
  page.version();
  await turns(3);
  Object.assign(session, { authMode: 'authenticated', isLoading: false });
  page.version();
  await turns(3);
  page.version();
  const reads = page.requested.filter((url) => url === RESET_STATUS).length;
  if (reads !== 1)
    wrong.push(
      `a page whose sign-in check answered as an account holder sent ${reads} reset-status reads, not 1`
    );

  assert.deepEqual(
    wrong,
    [],
    `the reset-status read did not wait for an account holder: ${wrong.join('; ')}`
  );
});
