import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import {
  descriptionInput,
  editSaveButton,
  openThemePage,
  themeToml
} from './stored-theme-files.mjs';
import { waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// Management > Themes: a theme file changed on disk and picked again is uploaded again, and a copy
// of a community theme keeps its badge and its original's name through every edit.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

/**
 * Presses Browse Files and picks `file` in the dialog it opens. The browser itself sets the file, so
 * it sends the page a change event only when the pick differs from the one the input still holds;
 * Playwright's own `setFiles` sends that event every time.
 */
const pickFile = async (page, devtools, file) => {
  const chooser = page.waitForEvent('filechooser');
  await page.getByRole('button', { name: t('management.themes.browseFiles') }).click();
  await chooser;
  const { result } = await devtools.send('Runtime.evaluate', {
    expression: `document.querySelector('input[type="file"][accept=".toml"]')`
  });
  await devtools.send('DOM.setFileInputFiles', { objectId: result.objectId, files: [file] });
  await page.evaluate(settle);
};

test(
  'a theme file changed on disk and picked again with Browse Files is uploaded again',
  runsIfPlaywright,
  async () => {
    const folder = await mkdtemp(path.join(tmpdir(), 'theme-file-'));
    const corrected = themeToml('mine', 'Mine', { primaryColor: '#cc4400' });
    const firstPicks = [
      {
        label: 'the first pick was uploaded',
        text: themeToml('mine', 'Mine'),
        failUploads: false,
        uploads: 1,
        notice: 'management.themes.notifications.uploadSuccess'
      },
      {
        label: 'the server refused the first pick',
        text: themeToml('mine', 'Mine'),
        failUploads: true,
        uploads: 1,
        notice: 'management.themes.notifications.uploadFailed'
      },
      {
        label: 'the page refused the first pick as too large',
        text: themeToml('mine', 'Mine', { css: ' '.repeat(1024 * 1024) }),
        failUploads: false,
        uploads: 0,
        notice: 'management.themes.notifications.fileTooLarge'
      }
    ];
    const failures = [];
    try {
      await withBrowser(async (browser) => {
        for (const first of firstPicks) {
          const { context, page, state } = await openThemePage(browser, {});
          try {
            const devtools = await context.newCDPSession(page);
            const file = path.join(folder, 'mine.toml');
            await writeFile(file, first.text);
            state.failUploads = first.failUploads;
            await pickFile(page, devtools, file);
            await page.getByText(t(first.notice)).first().waitFor();
            assert.equal(state.uploads.length, first.uploads, `${first.label}: first pick`);

            await writeFile(file, corrected);
            state.failUploads = false;
            await pickFile(page, devtools, file);
            await waitFor(
              () => state.uploads.length === first.uploads + 1,
              `${first.label}: the changed file picked again was never uploaded`
            ).catch((error) => failures.push(error.message));
          } finally {
            await context.close();
          }
        }
      });
    } finally {
      await rm(folder, { recursive: true, force: true });
    }
    assert.deepEqual(failures, [], failures.join('\n'));
  }
);

test(
  'a copy of a community theme keeps its Custom badge and its Based on line after a second edit',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, {
        nord: themeToml('nord', 'Nord', { isCommunityTheme: true })
      });
      try {
        const copyCard = v.page
          .locator('.grid > *', { has: v.page.getByText('Nord (Custom)', { exact: true }) })
          .first();
        const edit = async (name, description) => {
          const dialog = await v.openEdit(name);
          await descriptionInput(dialog).fill(description);
          await editSaveButton(dialog).click();
          await copyCard.getByText(description, { exact: true }).waitFor();
          await v.page.evaluate(settle);
        };
        const shown = async () => ({
          badge: await copyCard
            .getByText(t('management.themes.customBadge'), { exact: true })
            .count(),
          basedOn: await copyCard
            .getByText(`${t('management.themes.basedOn')} Nord`, { exact: true })
            .count()
        });

        await edit('Nord', 'First edit');
        assert.deepEqual(await shown(), { badge: 1, basedOn: 1 }, 'the card of the new copy');

        await edit('Nord (Custom)', 'Second edit');
        assert.deepEqual(
          await shown(),
          { badge: 1, basedOn: 1 },
          'the card of the copy lost its Custom badge or its Based on line after the second edit'
        );
        assert.match(
          v.state.files.get('nord-custom'),
          /^basedOn = "Nord"$/m,
          'the stored copy no longer names the theme it was based on'
        );
      } finally {
        await v.context.close();
      }
    });
  }
);
