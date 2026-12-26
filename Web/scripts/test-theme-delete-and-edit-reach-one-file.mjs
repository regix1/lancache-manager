import assert from 'node:assert/strict';
import test from 'node:test';
import { themeCard } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import {
  confirmButton,
  descriptionInput,
  editSaveButton,
  onThemePage,
  themeToml,
  versionOf
} from './stored-theme-files.mjs';
import { putBackButton, waitFor } from './tab-page.mjs';
import { settle, translator } from './transpile-module.mjs';

/**
 * Two theme files can have one id: `MyTheme.toml` and a copied `My Theme.toml`. A delete or an edit
 * on Management > Themes reaches the file its dialog was opened for, in the version it showed, and
 * leaves the other one alone. Runs only with PLAYWRIGHT_PATH set, after `npm run build`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const EXACT = 'MyTheme';
const COPIED = 'My Theme';
const exactText = themeToml(EXACT, 'Shown first');
const copiedText = themeToml(EXACT, 'Copied file');
const newerText = themeToml(EXACT, 'Newer text');

const openDeleteAll = async ({ page }) => {
  await page
    .locator(`button[aria-label="${t('management.actions.menuLabel')}"]`)
    .first()
    .click();
  await page.evaluate(settle);
  await page.getByText(t('management.themes.deleteAllCustom'), { exact: true }).click();
  const dialog = page.locator('[role="dialog"]').last();
  await dialog.waitFor({ state: 'visible' });
  return dialog;
};

/**
 * What happens to the files between opening the dialog and its last press. With `lost`, a first
 * press deletes the theme and its answer never arrives, so the dialog stays open for the second.
 */
const MEANWHILE = [
  {
    label: 'the copied file has the id now',
    lost: true,
    files: { [EXACT]: exactText, [COPIED]: copiedText },
    kept: { [COPIED]: copiedText }
  },
  {
    label: 'the copied file has the id now, with the same text',
    lost: true,
    files: { [EXACT]: exactText, [COPIED]: exactText },
    kept: { [COPIED]: exactText }
  },
  {
    label: 'a new theme has the file name now',
    lost: true,
    files: { [EXACT]: exactText },
    change: (stored) => stored.set(EXACT, newerText),
    kept: { [EXACT]: newerText },
    refused: true
  },
  {
    label: 'somebody edited the theme',
    files: { [EXACT]: exactText, [COPIED]: copiedText },
    change: (stored) => stored.set(EXACT, newerText),
    kept: { [EXACT]: newerText, [COPIED]: copiedText },
    refused: true
  },
  {
    label: 'somebody else deleted the theme',
    files: { [EXACT]: exactText, [COPIED]: copiedText },
    change: (stored) => stored.delete(EXACT),
    kept: { [COPIED]: copiedText }
  }
];

const OTHER = 'other';

for (const all of [false, true]) {
  for (const { label, lost, files, change, kept, refused } of MEANWHILE) {
    test(
      `${all ? '"Delete all"' : 'a delete'} removes only the file it showed: ${label}`,
      runsIfPlaywright,
      onThemePage(
        all ? { ...files, [OTHER]: themeToml(OTHER, 'Other theme') } : files,
        async (v) => {
          const { state, page } = v;
          await themeCard(page, 'Shown first').waitFor();
          const dialog = all ? await openDeleteAll(v) : await v.openDelete('Shown first');
          if (lost) {
            state.loseDelete = true;
            const listReads = state.listGets.length;
            await confirmButton(dialog).click();
            await waitFor(
              () => !state.files.has(EXACT) && state.listGets.length > listReads,
              'the first press did not delete the theme'
            );
            await waitFor(
              async () => !(await confirmButton(dialog).isDisabled()),
              'the dialog closed or stayed locked after a lost answer'
            );
          }
          change?.(state.files);
          await confirmButton(dialog).click();
          await dialog.waitFor({ state: 'hidden' });
          assert.deepEqual(Object.fromEntries(state.files), kept);
          for (const sent of state.deletes.filter(({ id }) => id === EXACT)) {
            assert.deepEqual(sent, {
              id: EXACT,
              fileName: `${EXACT}.toml`,
              expectedVersion: versionOf(exactText)
            });
          }

          const message = page.getByText(t('errors.themes.changedMeanwhile'));
          if (!refused) {
            assert.equal(await message.count(), 0);
            return;
          }
          await message.first().waitFor();
          // The list shows the newer theme, and a delete of what it shows goes through.
          await themeCard(page, 'Newer text').waitFor();
          await v.deleteTheme('Newer text');
          assert.deepEqual([...state.files.keys()], Object.keys(kept).slice(1));
        }
      )
    );
  }
}

/** Saves `first` with the answer held, types `then` meanwhile, and leaves the dialog open on it. */
const saveWhileTyping = async (v, dialog, first, then) => {
  const sent = v.state.uploads.length;
  await descriptionInput(dialog).fill(first);
  v.state.uploadHold = deferred();
  await editSaveButton(dialog).click();
  await waitFor(() => v.state.uploads.length === sent + 1, 'the edit was not sent');
  await descriptionInput(dialog).fill(then);
  v.state.uploadHold.resolve();
  v.state.uploadHold = null;
  await waitFor(
    async () => !(await editSaveButton(dialog).isDisabled()),
    'the dialog stayed locked after the save'
  );
  await v.page.evaluate(settle);
};

for (const listFails of [false, true]) {
  test(
    `an edit of a copied file saves twice, after a refusal, and is deleted${listFails ? ' without a list read' : ''}`,
    runsIfPlaywright,
    onThemePage({ [COPIED]: copiedText }, async (v) => {
      const { state } = v;
      const dialog = await v.openEdit('Copied file');
      if (listFails) {
        // Nothing the page reads can tell it that the id means another file from now on.
        state.failReads = true;
        state.files.set(EXACT, exactText);
      }
      await saveWhileTyping(v, dialog, 'one', 'two');
      assert.match(state.files.get(COPIED), /description = "one"/);
      await saveWhileTyping(v, dialog, 'two', 'three');
      assert.match(state.files.get(COPIED), /description = "two"/);

      state.files.set(COPIED, newerText);
      await editSaveButton(dialog).click();
      await putBackButton(dialog).click();
      await editSaveButton(dialog).click();
      await dialog.waitFor({ state: 'hidden' });
      assert.match(state.files.get(COPIED), /description = "three"/);
      assert.deepEqual(
        state.uploads.map(({ fileName }) => fileName),
        Array(4).fill(`${COPIED}.toml`)
      );

      await v.deleteTheme('Copied file');
      assert.deepEqual([...state.files], listFails ? [[EXACT, exactText]] : []);
    })
  );
}
