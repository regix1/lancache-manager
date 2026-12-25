import assert from 'node:assert/strict';
import test from 'node:test';
import { mountNicknames } from './nickname-context.mjs';
import { compileToUrl } from './transpile-module.mjs';

/**
 * A client group picked as a filter means nothing to a viewer who may not read nicknames: sent on
 * as an address it matches no download. The provider says when the nicknames are hidden, and the
 * filter in force is then "all".
 */

const { activeClientFilter } = await import(
  await compileToUrl('../src/utils/clientFilterOptions.ts', {
    './clientLabel': await compileToUrl('../src/utils/clientLabel.ts')
  })
);

const hiddenFor = async ({ authMode, showClientNicknames, mockMode = false }) => {
  const page = mountNicknames({ authMode, isLoading: false }, { prefs: { showClientNicknames } });
  page.mock.mockMode = mockMode;
  page.shown();
  await page.settle();
  const { nicknamesHidden } = page.shown();
  page.unmount();
  return nicknamesHidden;
};

test('nicknames are hidden only from a guest whose switch is off, and never in mock mode', async () => {
  assert.equal(await hiddenFor({ authMode: 'guest', showClientNicknames: false }), true);
  assert.equal(await hiddenFor({ authMode: 'guest', showClientNicknames: true }), false);
  assert.equal(await hiddenFor({ authMode: 'authenticated', showClientNicknames: false }), false);
  assert.equal(
    await hiddenFor({ authMode: 'guest', showClientNicknames: false, mockMode: true }),
    false
  );
});

test('a picked group counts as all clients only while the nicknames are hidden', () => {
  assert.equal(activeClientFilter('group-5', true), 'all');
  assert.equal(activeClientFilter('group-5', false), 'group-5');
  assert.equal(activeClientFilter('10.0.0.5', true), '10.0.0.5');
  assert.equal(activeClientFilter('all', true), 'all');
});
