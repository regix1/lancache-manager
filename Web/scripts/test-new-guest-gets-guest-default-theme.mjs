import assert from 'node:assert/strict';
import test from 'node:test';
import { answerGet, answers, GUEST, openTab, waitFor } from './tab-page.mjs';
import { english, settle, withBrowser } from './transpile-module.mjs';

// A person who opens the app for the first time and continues as a guest gets the theme an admin
// chose for guests. It is not stored as that guest's own pick, so a later change of the default
// reaches the guest too. Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

test(
  'a new guest gets the default theme for guests, with nothing stored as a pick of its own',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const stub = answers();
      const signedIn = stub['/api/auth/status'];
      stub['/api/auth/status'] = {
        ...signedIn,
        isAuthenticated: false,
        sessionType: null,
        sessionId: null,
        accountId: null,
        isMainAdmin: false,
        expiresAt: null
      };
      // The server holds no pick of this guest's own.
      stub['/api/user-preferences'] = { ...stub['/api/user-preferences'], selectedTheme: null };
      stub['/api/themes/preferences/guest'] = { themeId: 'light-default' };

      const picks = [];
      let preferenceReads = 0;
      const read = answerGet(
        '/api/user-preferences',
        (route) => {
          preferenceReads += 1;
          return route.fulfill({ json: stub['/api/user-preferences'] });
        },
        stub
      );
      const route = async (sent) => {
        const request = sent.request();
        const { pathname } = new URL(request.url());
        if (request.method() === 'POST' && pathname === '/api/auth/guest') {
          stub['/api/auth/status'] = { ...signedIn, ...GUEST };
          return sent.fulfill({ json: { success: true } });
        }
        if (
          request.method() === 'PATCH' &&
          pathname.toLowerCase() === '/api/user-preferences/selectedtheme'
        ) {
          const themeId = request.postDataJSON();
          picks.push(themeId);
          stub['/api/user-preferences'].selectedTheme = themeId;
          return sent.fulfill({ json: {} });
        }
        return read(sent);
      };

      const continueAsGuest = english('modals.auth.guestMode.continueButton', { count: 6 });
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'dashboard',
        shown: `button:has-text("${continueAsGuest}")`
      });
      try {
        const painted = () =>
          page.evaluate(() => globalThis.document.documentElement.getAttribute('data-theme-id'));
        assert.equal(await painted(), 'dark-default', 'the page draws dark before the sign-in');

        await page.getByRole('button', { name: continueAsGuest }).click();
        await waitFor(() => preferenceReads > 0, 'the guest sign-in read no preferences');
        const failures = [];
        await waitFor(
          async () => (await painted()) === 'light-default',
          'the new guest does not see light-default, the theme the admin chose for guests'
        ).catch((error) => failures.push(error.message));
        await page.evaluate(settle);
        if (picks.length > 0)
          failures.push(`${picks.join(', ')} was stored as the guest's own pick`);

        // The admin changes the default while the guest is on the page.
        stub['/api/themes/preferences/guest'] = { themeId: 'graphite' };
        hub.send('DefaultGuestThemeChanged', { newThemeId: 'graphite' });
        await waitFor(
          async () => (await painted()) === 'graphite',
          'the guest does not get graphite, the new default the admin chose for guests'
        ).catch((error) => failures.push(error.message));
        assert.deepEqual(failures, [], failures.join('\n'));
      } finally {
        await context.close();
      }
    });
  }
);
