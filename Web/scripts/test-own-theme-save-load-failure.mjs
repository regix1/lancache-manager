import assert from 'node:assert/strict';
import test from 'node:test';
import { ownPane, SAVE_FAILED_KEY } from './session-preferences-pane.mjs';

/**
 * Picking a theme on your own session stores it on the server, then downloads the theme file to
 * repaint the page. When only that download fails the server already holds the new theme, so the
 * row has to keep showing it and the pane must not say the save failed. The shipped `writePreference`,
 * the step the pane's Save runs per row, runs against a server that stores every write and a theme
 * download that fails.
 */

/** Lets every pending `.then`/`await` continuation run. */
const settle = () => new Promise((resolve) => setImmediate(resolve));

/** The two ways the theme file download fails: the server answers an error, or the network drops. */
const downloadFailures = [
  ['the theme file read answers 500', async () => Promise.reject(new Error('HTTP 500'))],
  [
    'the theme file read loses the network',
    async () => Promise.reject(new TypeError('Failed to fetch'))
  ]
];

for (const [name, themeDownload] of downloadFailures) {
  test(`own theme saved while ${name}: the row keeps the new theme and no save failure shows`, async () => {
    const pane = ownPane(themeDownload);

    pane.savePreference('selectedTheme', 'custom-ocean');
    await settle();
    await settle();

    assert.equal(pane.server.current.selectedTheme, 'custom-ocean', 'the server stored the pick');
    assert.equal(
      pane.shown.value.selectedTheme,
      'custom-ocean',
      'the theme row went back to the old theme although the server holds the new one'
    );
    assert.deepEqual(
      pane.notices
        .filter((notice) => notice.message === SAVE_FAILED_KEY)
        .map((notice) => notice.message),
      [],
      'the pane reported the theme save as failed although the server stored it'
    );
  });
}
