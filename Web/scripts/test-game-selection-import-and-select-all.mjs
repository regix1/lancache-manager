import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import { browserBundle } from './browser-bundle.mjs';
import { locales, reactScript, settle } from './transpile-module.mjs';

const PLAYWRIGHT_PATH = process.env.PLAYWRIGHT_PATH;

const PICKER_HARNESS_ENTRY = `
  import React, { useState } from 'react';
  import { createRoot } from 'react-dom/client';
  import '@/i18n';
  import { GameSelectionModal } from '@components/features/prefill/GameSelectionModal';
  import { NotificationsContext } from '@contexts/notifications/NotificationsContext.types';

  const notifications = {
    notifications: [],
    addNotification: () => 'n-1',
    updateNotification: () => undefined,
    removeNotification: () => undefined,
    clearCompletedNotifications: () => undefined,
    updateNotificationStatus: () => undefined
  };

  let root = null;

  globalThis.mountGamePicker = async ({ games, selectedAppIds, cachedAppIds = [] }) => {
    const saved = [];
    globalThis.savedSelections = saved;

    function Host() {
      const [opened, setOpened] = useState(true);
      const [selected, setSelected] = useState(selectedAppIds);
      return (
        <NotificationsContext.Provider value={notifications}>
          <GameSelectionModal
            opened={opened}
            onClose={() => setOpened(false)}
            serviceId="steam"
            games={games}
            selectedAppIds={selected}
            cachedAppIds={cachedAppIds}
            onSave={async (ids) => {
              saved.push(ids);
              setSelected(ids);
            }}
          />
        </NotificationsContext.Provider>
      );
    }

    const container = globalThis.document.getElementById('root');
    if (root) root.unmount();
    root = createRoot(container);
    root.render(<Host />);
  };
`;

const en = locales.en;

const withPickerPage = async (run) => {
  const { chromium } = await import(pathToFileURL(PLAYWRIGHT_PATH).href);
  const code = await browserBundle(PICKER_HARNESS_ENTRY);
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage();
    await page.setContent('<!doctype html><html><body><div id="root"></div></body></html>');
    await page.addScriptTag({ content: reactScript() });
    await page.addScriptTag({ content: code });
    await run(page);
  } finally {
    await browser.close();
  }
};

/**
 * Importing App IDs in the Steam game picker must report how many games were added, already
 * selected, and missing from the library, and clear the input box when games were added.
 */
test(
  'importing Steam App IDs reports accurate counts and clears the input box',
  { skip: !PLAYWRIGHT_PATH },
  async () => {
    await withPickerPage(async (page) => {
      await page.evaluate((options) => globalThis.mountGamePicker(options), {
        games: [
          { appId: '10', name: 'Portal 2' },
          { appId: '20', name: 'Half-Life 2' },
          { appId: '30', name: 'Team Fortress 2' }
        ],
        selectedAppIds: ['30']
      });
      await page.evaluate(settle);

      const dialog = page.getByRole('dialog');
      await dialog
        .getByRole('button', { name: en.prefill.gameSelection.importAppIds, exact: true })
        .click();
      await page.evaluate(settle);

      const textarea = dialog.locator('textarea');
      await textarea.click();
      await textarea.pressSequentially('10, 20, 30');
      await dialog
        .getByRole('button', { name: en.prefill.gameSelection.import, exact: true })
        .click();
      await page.evaluate(settle);

      const resultText = await dialog.innerText();
      const remainingInput = await textarea.inputValue();
      const selectedCount = await dialog
        .locator('section.game-selection-modal__pane--selected button[data-game-app-id]')
        .count();

      assert.equal(selectedCount, 3, 'all three valid games should be in the Selected pane');
      assert.equal(
        resultText.includes(en.prefill.gameSelection.noValidAppIds),
        false,
        `import showed "${en.prefill.gameSelection.noValidAppIds}" even though 2 games were added; textarea="${remainingInput}"`
      );
      assert.equal(
        remainingInput,
        '',
        'import must clear the App ID input box after adding valid games'
      );
      assert.ok(
        resultText.includes(en.prefill.gameSelection.importAdded.replace('{{count}}', '2')),
        `expected import summary to report 2 added games, got: ${resultText}`
      );
      assert.ok(
        resultText.includes(
          en.prefill.gameSelection.importAlreadySelected.replace('{{count}}', '1')
        ),
        `expected import summary to report 1 already selected game, got: ${resultText}`
      );
    });
  }
);

/**
 * Pressing Select All while a search filter is active must add the matching visible games without
 * removing already-selected games hidden by the search, while still keeping hidden unselected
 * cached games out when Show Cached is turned off.
 */
test(
  'Select All with a search filter keeps selected games hidden by the search',
  { skip: !PLAYWRIGHT_PATH },
  async () => {
    await withPickerPage(async (page) => {
      const games = [
        { appId: '10', name: 'Alpha' },
        { appId: '20', name: 'Beta' },
        { appId: '30', name: 'Half-Life 2' },
        { appId: '40', name: 'Gamma' }
      ];

      await page.evaluate((options) => globalThis.mountGamePicker(options), {
        games,
        selectedAppIds: ['10', '40'],
        cachedAppIds: ['20']
      });
      await page.evaluate(settle);

      const dialog = page.getByRole('dialog');
      await dialog.getByPlaceholder(en.prefill.placeholders.searchGames).fill('half');
      await page.evaluate(settle);

      await dialog.getByRole('button', { name: en.common.selectAll, exact: true }).click();
      await page.evaluate(settle);

      await dialog
        .getByRole('button', { name: en.prefill.gameSelection.saveSelection, exact: true })
        .click();
      await page.evaluate(settle);

      const savedWithSearch = await page.evaluate(() =>
        [...(globalThis.savedSelections[0] ?? [])].sort()
      );
      assert.deepEqual(
        savedWithSearch,
        ['10', '30', '40'],
        `Select All while searching "half" saved ${JSON.stringify(savedWithSearch)}, expected ["10","30","40"]`
      );

      // With Show Cached toggled off and no search, unselected cached game "20" stays out while
      // already-selected game "10" and visible games "30" and "40" are saved.
      await page.evaluate((options) => globalThis.mountGamePicker(options), {
        games,
        selectedAppIds: ['10'],
        cachedAppIds: ['20']
      });
      await page.evaluate(settle);

      await dialog
        .getByRole('button', { name: en.prefill.gameSelection.showCached, exact: true })
        .click();
      await page.evaluate(settle);
      await dialog.getByRole('button', { name: en.common.selectAll, exact: true }).click();
      await page.evaluate(settle);
      await dialog
        .getByRole('button', { name: en.prefill.gameSelection.saveSelection, exact: true })
        .click();
      await page.evaluate(settle);

      const savedWithHiddenCached = await page.evaluate(() =>
        [...(globalThis.savedSelections[0] ?? [])].sort()
      );
      assert.deepEqual(
        savedWithHiddenCached,
        ['10', '30', '40'],
        `Select All with cached games hidden must exclude unselected cached game 20, got ${JSON.stringify(savedWithHiddenCached)}`
      );
    });
  }
);
