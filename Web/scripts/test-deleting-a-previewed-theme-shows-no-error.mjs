import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, turns } from './component-hooks.mjs';
import { ofType } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  mountManager,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * An admin previews a custom theme and deletes it. The server deletes the file, tells every page
 * that the themes changed, and answers the delete. The page reads the previewed theme on that
 * announcement and is told that it is gone. The delete worked, so the page shows no error, whichever
 * of the three reaches it first, and it paints the chosen theme again.
 */

const PREVIEWED = 'previewed';
const ANNOUNCED = 'the server announces the change';
const FILE_GONE = 'the read of the deleted theme is answered';
const ANSWERED = 'the delete is answered';

// The page reads the deleted theme only because of the announcement.
const ORDERS = ordersOf([ANNOUNCED, FILE_GONE, ANSWERED]).filter(
  (order) => order.indexOf(ANNOUNCED) < order.indexOf(FILE_GONE)
);

/** Deletes the previewed theme with `chosen` as the chosen one, and returns what the page showed. */
const deletePreviewed = async (chosen, order) => {
  const page = await themePage();
  const { themeService } = page;
  const previewed = customTheme(PREVIEWED);
  const manager = mountManager({
    page,
    themes: () => [customTheme('chosen'), previewed],
    selectedTheme: chosen
  });
  const messages = [];
  globalThis.window.addEventListener('show-toast', ({ detail }) => messages.push(detail.message));

  const deletion = deferred();
  const reads = [];
  globalThis.fetch = (url, options = {}) => {
    const { pathname } = new URL(String(url), 'http://localhost');
    if (options.method === 'DELETE') return deletion.promise;
    if (pathname === '/api/themes/chosen')
      return Promise.resolve(reply(200, customTheme('chosen')));
    assert.equal(pathname, `/api/themes/${PREVIEWED}`);
    const read = deferred();
    reads.push(read);
    return read.promise;
  };

  page.store.setItem(SELECTED_THEME, chosen);
  themeService.setupPreferenceListeners();
  themeService.setOriginalThemeBeforePreview(chosen);
  themeService.setPreviewTheme(PREVIEWED);
  themeService.currentTheme = previewed;

  try {
    manager.drawn();
    await turns(4);
    manager.card(PREVIEWED).props.onDelete(PREVIEWED, PREVIEWED);
    const deleting = ofType(manager.drawn(), 'ConfirmationModal')
      .find(({ props }) => props.opened)
      .props.onConfirm();
    await turns(2);

    const steps = {
      [ANNOUNCED]: () => globalThis.window.dispatchEvent(new Event('themes-changed')),
      [FILE_GONE]: () => reads.forEach((read) => read.resolve(bareAnswer(404))),
      [ANSWERED]: async () => {
        deletion.resolve(reply(200, { success: true }));
        await deleting;
      }
    };
    for (const step of order) {
      await steps[step]();
      await turns(6);
    }
    return {
      messages: [...messages, ...manager.notified],
      painted: page.painted.at(-1),
      preview: themeService.getPreviewTheme()
    };
  } finally {
    manager.unmount();
  }
};

test('deleting the custom theme on preview shows no error, in every order of the answers', async () => {
  const failures = [];
  for (const chosen of ['chosen', 'dark-default'])
    for (const order of ORDERS)
      await withBrowserGlobals(async () => {
        const shown = await quietConsole(() => deletePreviewed(chosen, order));
        const label = `${chosen} chosen; ${order.join(', then ')}`;
        assert.equal(shown.preview, null, `the preview goes on: ${label}`);
        assert.equal(shown.painted, chosen, `the chosen theme is not back: ${label}`);
        if (shown.messages.length > 0) failures.push(`${label}: ${shown.messages.join(', ')}`);
      });
  assert.deepEqual(
    failures,
    [],
    `the delete worked and the page still shows an error:\n${failures.join('\n')}`
  );
});
