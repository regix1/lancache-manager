import assert from 'node:assert/strict';
import test from 'node:test';
import { appTranslator, locales } from './transpile-module.mjs';

/**
 * A canceled Epic sign-in records `errors.integration.signInCanceled`, so both English and Chinese
 * locales must define that key with canceled wording distinct from the expired-window and catalog
 * refresh cancel texts.
 */

const KEY = 'errors.integration.signInCanceled';

test('errors.integration.signInCanceled is defined in English and Chinese with canceled text', () => {
  const enText = appTranslator.getFixedT('en')(KEY);
  const zhText = appTranslator.getFixedT('zh')(KEY);
  const steamEn = appTranslator.getFixedT('en')('errors.steam.signInCanceled');
  const steamZh = appTranslator.getFixedT('zh')('errors.steam.signInCanceled');

  assert.equal(locales.en.errors.integration.signInCanceled, steamEn);
  assert.equal(locales.zh.errors.integration.signInCanceled, steamZh);
  assert.equal(enText, 'Sign-in was canceled.');
  assert.equal(zhText, '登录已取消。');
  assert.notEqual(enText, appTranslator.getFixedT('en')('errors.integration.attemptExpired'));
  assert.notEqual(zhText, appTranslator.getFixedT('zh')('errors.integration.attemptExpired'));
  assert.notEqual(enText, appTranslator.getFixedT('en')('signalr.epicMapping.canceled'));
  assert.notEqual(zhText, appTranslator.getFixedT('zh')('signalr.epicMapping.canceled'));
});
