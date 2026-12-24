import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { DISPLAY_EVENTS, SERVER_ROW } from './display-preferences-card.mjs';
import { bareAnswer, noAnswer, reply } from './sign-out-auth-service.mjs';
import { themePage, withBrowserGlobals } from './theme-page.mjs';
import { preferencesServiceUrl } from './transpile-module.mjs';

/**
 * An account whose theme was picked on another computer signs in here, where the browser remembers
 * an older theme, and the preferences read fails. The page cannot tell what is stored, so it keeps
 * what is on screen and stores nothing: the account's theme stays the one picked last. Runs the
 * shipped theme service on the shipped preferences service.
 */

const FAILED_READS = [
  ['the server answers 500', () => bareAnswer(500)],
  ['the connection drops', () => noAnswer()],
  ['a proxy answers with a page that is not the preferences', () => bareAnswer(200)]
];

/** Signs in with the account's `row` on the server; each read is answered by the next of `reads`. */
const signIns = async (row, reads) => {
  const stored = { ...SERVER_ROW, ...row };
  const page = await themePage({
    '@utils/constants': DISPLAY_EVENTS,
    './preferences.service': await preferencesServiceUrl()
  });
  globalThis.window = new EventTarget();
  const themes = page.themeService.getBuiltInThemes();
  // The page load paints the theme this browser remembers, before the sign-in is known.
  page.themeService.applyTheme(themes.find((theme) => theme.meta.id === 'light-default'));
  let sent = 0;
  globalThis.fetch = async (url, options = {}) => {
    const key = String(url).split('/user-preferences/')[1];
    if (options.method === 'PATCH') {
      stored[key] = JSON.parse(options.body);
      return reply(200, {});
    }
    const read = reads[sent];
    sent += 1;
    return read === undefined ? reply(200, stored) : read();
  };
  const signIn = () => quietConsole(() => page.themeService.reloadThemeAfterAuth(true));
  return { page, stored, signIn, sent: () => sent };
};

test('a failed read of the preferences at sign-in leaves the stored theme and the page as they were', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    for (const [label, failedRead] of FAILED_READS) {
      {
        const { page, stored, signIn, sent } = await signIns({ selectedTheme: 'graphite' }, [
          failedRead
        ]);
        await signIn();
        assert.ok(sent() > 0, `${label}: the sign-in read no preferences`);
        if (stored.selectedTheme !== 'graphite')
          failures.push(
            `${label}: the account's stored graphite was replaced with ${stored.selectedTheme}`
          );
        if (sent() === 1 && page.painted.at(-1) !== 'light-default')
          failures.push(`${label}: the page changed from light-default to ${page.painted.at(-1)}`);
      }

      // The same account signs in again without a page load: `App.tsx` reads the preferences again
      // for the new session, and this read fails after the first one answered.
      {
        const { page, signIn } = await signIns({ selectedTheme: 'graphite', sharpCorners: true }, [
          undefined,
          failedRead
        ]);
        await signIn();
        assert.equal(page.themeService.getSharpCornersSync(), true, 'the first read is taken');
        await signIn();
        if (!page.themeService.getSharpCornersSync())
          failures.push(`${label}: the page dropped the account's sharp corners`);
      }
    }
    assert.deepEqual(failures, [], failures.join('\n'));
  });
});
