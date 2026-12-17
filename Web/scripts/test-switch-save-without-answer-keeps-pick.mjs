import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { DISPLAY_EVENTS } from './display-preferences-card.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { customTheme, themePage, withBrowserGlobals } from './theme-page.mjs';
import { moduleUrl, preferencesServiceUrl } from './transpile-module.mjs';

/**
 * A display switch save that gets no answer in 10 s may still be stored: the server takes no request
 * token for it. So the switch keeps the pick, and the server read the theme service sends next says
 * what the server holds. Putting the switch back at the deadline would show the old value while the
 * server may be storing the new one, then flip it again when the broadcast lands. Runs the shipped
 * theme service on the shipped preferences service, with the save left unanswered until its deadline.
 */

const SAVE_DEADLINE_MS = 10000;

test('a switch save nothing answers keeps the pick until the server read says what it holds', async (t) => {
  await withBrowserGlobals(async () => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const page = await themePage({
      '@utils/constants': DISPLAY_EVENTS,
      './preferences.service': await preferencesServiceUrl({
        './api.service': moduleUrl(
          `export default class ApiService {
             static getJsonFetchOptions(body, options = {}) {
               return { ...options, body: JSON.stringify(body) };
             }
           }`
        )
      })
    });
    const reads = [];
    // The save is the connection nothing answers; each read of the row waits for the test.
    globalThis.fetch = (_url, options = {}) => {
      if (options.method === 'PATCH')
        return new Promise((_, reject) => {
          options.signal?.addEventListener('abort', () =>
            reject(new DOMException('The operation was aborted.', 'AbortError'))
          );
        });
      const read = deferred();
      reads.push(read);
      return read.promise;
    };
    globalThis.window = new EventTarget();
    globalThis.document = { documentElement: { setAttribute: () => undefined } };
    page.themeService.initializePreferences({ sharpCorners: false });
    page.themeService.currentTheme = customTheme('dark-default');

    const saving = page.themeService.setSharpCorners(true);
    await turns(3);
    t.mock.timers.tick(SAVE_DEADLINE_MS);
    await turns(5);

    assert.equal(reads.length, 1, 'no server read followed the save nothing answered');
    assert.equal(
      page.themeService.getSharpCornersSync(),
      true,
      'the switch went back to its old value before the server said what it holds'
    );

    // The server never stored the pick, so its row still has the switch off.
    reads[0].resolve({ ok: true, json: async () => ({ sharpCorners: false }) });
    assert.equal(await saving, 'noAnswer');
    assert.equal(
      page.themeService.getSharpCornersSync(),
      false,
      'the server read did not settle the switch on the value the server holds'
    );
  });
});
