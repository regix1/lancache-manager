import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import {
  descriptionInput,
  editSaveButton,
  openThemePage,
  themeToml,
  versionOf
} from './stored-theme-files.mjs';
import { putBackButton, showTab, showing, waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// Checks editing, creating, deleting, and importing themes against concurrent edits, taken names,
// deleted targets, lost answers, unreadable newer files, failed list reads, and held list reads.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const nameInput = (dialog) => dialog.locator('input[type="text"]').nth(0);
const authorInput = (dialog) => dialog.locator('input[type="text"]').nth(1);
const primaryColorInput = (dialog) => dialog.locator('input[type="text"]').nth(2);
const createSaveButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.create.saveButton') });
const alertBox = (dialog) => dialog.locator('.alert-error');
const inlineError = (dialog) => dialog.locator('p[role="alert"]');
const closeXButton = (dialog) =>
  dialog.locator(`button[aria-label="${t('common.close')}"]`).first();
const cancelButton = (dialog) => dialog.getByRole('button', { name: t('common.cancel') });

test(
  '1. edit refusal shows newer fields, puts typed name back, and saves on newer version',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine', {
        author: 'Old Author',
        description: 'Old desc',
        primaryColor: '#00aa88',
        css: '.old { color: red; }'
      });
      const newer = themeToml('mine', 'Theirs', {
        author: 'New Author',
        description: 'New desc',
        primaryColor: '#cc4400',
        css: '.new { color: blue; }'
      });
      const v = await openThemePage(browser, { mine: initial });
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Typed');
        v.state.files.set('mine', newer);
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 1,
          'refusal alert never appeared'
        );

        assert.equal(v.state.uploads[0].expectedVersion, versionOf(initial));
        assert.equal(v.state.uploads[0].createOnly, undefined);
        assert.equal(await dialog.isVisible(), true);
        assert.equal(await nameInput(dialog).inputValue(), 'Theirs');
        assert.equal(await authorInput(dialog).inputValue(), 'New Author');
        assert.equal(await descriptionInput(dialog).inputValue(), 'New desc');
        assert.equal(await primaryColorInput(dialog).inputValue(), '#cc4400');

        await dialog.getByText(t('modals.theme.form.customCss'), { exact: true }).click();
        await v.page.evaluate(settle);
        assert.equal(
          await dialog.locator('textarea').first().inputValue(),
          '.new { color: blue; }\n'
        );
        await dialog.getByText(t('modals.theme.form.themeInfo'), { exact: true }).click();
        await v.page.evaluate(settle);

        await putBackButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 0,
          'refusal alert stayed after put back'
        );
        assert.equal(await nameInput(dialog).inputValue(), 'Typed');

        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        assert.equal(v.state.uploads[1].expectedVersion, versionOf(newer));
        assert.match(v.state.files.get('mine'), /name = "Typed"/);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '2. closing after refusal asks nothing, closing after put back asks',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine');
      const newer = themeToml('mine', 'Theirs');
      const v = await openThemePage(browser, { mine: initial });
      try {
        let dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Typed');
        v.state.files.set('mine', newer);
        v.state.failReads = true;
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 1,
          'first refusal alert missing'
        );

        await cancelButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        assert.equal(await v.page.locator('[role="dialog"]').count(), 0);

        dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Typed two');
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 1,
          'second refusal alert missing'
        );
        await putBackButton(dialog).click();
        await waitFor(async () => (await alertBox(dialog).count()) === 0, 'refusal alert stayed');
        await cancelButton(dialog).click();
        await waitFor(
          async () => (await v.page.locator('[role="dialog"]').count()) === 2,
          'unsaved prompt missing after put back'
        );
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '3. typing during a held edit upload is restored after refusal',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine');
      const newer = themeToml('mine', 'Theirs');
      const v = await openThemePage(browser, { mine: initial });
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('First typed');
        v.state.files.set('mine', newer);
        v.state.uploadHold = deferred();
        await editSaveButton(dialog).click();
        await waitFor(() => v.state.uploads.length === 1, 'upload was not sent');

        await nameInput(dialog).fill('Later typed');
        v.state.uploadHold.resolve();
        v.state.uploadHold = null;
        await waitFor(
          async () => (await alertBox(dialog).count()) === 1,
          'refusal alert never appeared'
        );

        await putBackButton(dialog).click();
        await waitFor(async () => (await alertBox(dialog).count()) === 0, 'refusal alert stayed');
        assert.equal(await nameInput(dialog).inputValue(), 'Later typed');
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '4. edit and create dialogs stay open and ignore repeat save while save runs',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') });
      try {
        // Edit dialog
        const editDialog = await v.openEdit('Mine');
        await nameInput(editDialog).fill('Saving Edit');
        v.state.uploadHold = deferred();
        await editSaveButton(editDialog).click();
        await waitFor(() => v.state.uploads.length === 1, 'edit upload not sent');

        await cancelButton(editDialog).click();
        await closeXButton(editDialog).click();
        await v.page.keyboard.press('Escape');
        await v.page.mouse.click(5, 5);
        await editSaveButton(editDialog).click({ force: true });
        await v.page.evaluate(settle);
        assert.equal(await v.page.locator('[role="dialog"]').count(), 1);
        assert.equal(v.state.uploads.length, 1);

        v.state.uploadHold.resolve();
        v.state.uploadHold = null;
        await editDialog.waitFor({ state: 'hidden' });

        // Create dialog
        const createDialog = await v.openCreate();
        await nameInput(createDialog).fill('Brand New');
        v.state.uploadHold = deferred();
        await createSaveButton(createDialog).click();
        await waitFor(() => v.state.uploads.length === 2, 'create upload not sent');

        await cancelButton(createDialog).click();
        await closeXButton(createDialog).click();
        await v.page.keyboard.press('Escape');
        await v.page.mouse.click(5, 5);
        await createSaveButton(createDialog).click({ force: true });
        await v.page.evaluate(settle);
        assert.equal(await v.page.locator('[role="dialog"]').count(), 1);
        assert.equal(v.state.uploads.length, 2);

        v.state.uploadHold.resolve();
        v.state.uploadHold = null;
        await createDialog.waitFor({ state: 'hidden' });
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '5. unreadable newer file keeps typed text, shows error with no box, and next save replaces it',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine');
      const broken = '[meta]\nname = "Unreadable "quote""\nid = "mine"\n';
      const v = await openThemePage(browser, { mine: initial });
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Typed');
        v.state.files.set('mine', broken);
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await inlineError(dialog).count()) === 1,
          'unreadable error never appeared inside dialog'
        );

        assert.equal(await alertBox(dialog).count(), 0);
        assert.equal(
          await inlineError(dialog).textContent(),
          t('management.themes.errors.unreadable')
        );
        assert.equal(await nameInput(dialog).inputValue(), 'Typed');

        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        assert.equal(v.state.uploads[1].expectedVersion, versionOf(broken));
        assert.match(v.state.files.get('mine'), /name = "Typed"/);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '6. create with taken name shows nameTaken in dialog and keeps stored theme unchanged',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stored = themeToml('mine', 'Mine', { primaryColor: '#00aa88' });
      const v = await openThemePage(browser, { mine: stored });
      try {
        const dialog = await v.openCreate();
        await nameInput(dialog).fill('Mine');
        await primaryColorInput(dialog).fill('#ff00aa');
        await createSaveButton(dialog).click();
        await waitFor(
          async () => (await inlineError(dialog).count()) === 1,
          'nameTaken text never appeared inside create dialog'
        );

        assert.equal(v.state.uploads[0].createOnly, 'true');
        assert.equal(v.state.uploads[0].keepId, undefined);
        assert.equal(v.state.uploads[0].expectedVersion, undefined);
        assert.equal(await dialog.isVisible(), true);
        assert.equal(await nameInput(dialog).inputValue(), 'Mine');
        assert.equal(await primaryColorInput(dialog).inputValue(), '#ff00aa');
        assert.equal(await inlineError(dialog).textContent(), t('errors.themes.nameTaken'));
        assert.equal(
          await v.page.getByText(t('management.themes.notifications.createFailed')).count(),
          0
        );
        assert.equal(v.state.files.get('mine'), stored);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '7. editing community theme when copy exists shows nameTaken in edit dialog',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const community = themeToml('sage', 'Sage', { isCommunityTheme: true });
      const existingCopy = themeToml('sage-custom', 'My copy');
      const v = await openThemePage(browser, { sage: community, 'sage-custom': existingCopy });
      try {
        const dialog = await v.openEdit('Sage');
        await nameInput(dialog).fill('Another name');
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await inlineError(dialog).count()) === 1,
          'nameTaken text never appeared inside edit dialog'
        );

        assert.equal(v.state.uploads[0].createOnly, 'true');
        assert.equal(v.state.uploads[0].keepId, 'true');
        assert.equal(v.state.uploads[0].expectedVersion, undefined);
        assert.equal(await dialog.isVisible(), true);
        assert.equal(await nameInput(dialog).inputValue(), 'Another name');
        assert.equal(await inlineError(dialog).textContent(), t('errors.themes.nameTaken'));
        assert.equal(
          await v.page.getByText(t('management.themes.notifications.updateFailed')).count(),
          0
        );
        assert.equal(v.state.files.get('sage-custom'), existingCopy);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '8. failed save remounts error element in both dialogs and spaces name shows nameRequired',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') });
      try {
        v.state.failUploads = true;

        // Edit dialog repeat failure
        const editDialog = await v.openEdit('Mine');
        await editSaveButton(editDialog).click();
        await waitFor(
          async () => (await inlineError(editDialog).count()) === 1,
          'edit 503 error missing'
        );
        await v.page.evaluate(() => {
          globalThis.__firstEditError = globalThis.document.querySelector(
            '[role="dialog"] p[role="alert"]'
          );
        });
        await editSaveButton(editDialog).click();
        await waitFor(() => v.state.uploads.length === 2, 'second edit upload not sent');
        await waitFor(
          () =>
            v.page.evaluate(() => {
              const current = globalThis.document.querySelector('[role="dialog"] p[role="alert"]');
              return current !== null && current !== globalThis.__firstEditError;
            }),
          'edit error element did not remount on repeat failure'
        );
        assert.equal(
          await v.page.getByText(t('management.themes.notifications.updateFailed')).count(),
          0
        );
        await cancelButton(editDialog).click();
        await editDialog.waitFor({ state: 'hidden' });

        // Create dialog repeat failure + spaces name
        const createDialog = await v.openCreate();
        await nameInput(createDialog).fill('Fresh Theme');
        await createSaveButton(createDialog).click();
        await waitFor(
          async () => (await inlineError(createDialog).count()) === 1,
          'create 503 error missing'
        );
        await v.page.evaluate(() => {
          globalThis.__firstCreateError = globalThis.document.querySelector(
            '[role="dialog"] p[role="alert"]'
          );
        });
        await createSaveButton(createDialog).click();
        await waitFor(() => v.state.uploads.length === 4, 'second create upload not sent');
        await waitFor(
          () =>
            v.page.evaluate(() => {
              const current = globalThis.document.querySelector('[role="dialog"] p[role="alert"]');
              return current !== null && current !== globalThis.__firstCreateError;
            }),
          'create error element did not remount on repeat failure'
        );
        assert.equal(
          await v.page.getByText(t('management.themes.notifications.createFailed')).count(),
          0
        );

        v.state.failUploads = false;
        await nameInput(createDialog).fill('   ');
        await createSaveButton(createDialog).click();
        await waitFor(
          async () =>
            (await inlineError(createDialog).textContent()) ===
            t('management.themes.notifications.nameRequired'),
          'nameRequired error missing in create dialog'
        );
        assert.equal(v.state.uploads.length, 4);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '9. failed list read keeps custom themes and next edit uses answered version',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, {
        one: themeToml('one', 'One'),
        two: themeToml('two', 'Two')
      });
      try {
        v.state.failReads = true;

        let dialog = await v.openEdit('One');
        await nameInput(dialog).fill('One Renamed');
        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        const firstVersion = versionOf(v.state.files.get('one'));

        await waitFor(
          async () =>
            (await v.page.getByText(t('management.themes.notifications.loadFailed')).count()) > 0,
          'loadFailed box missing'
        );
        assert.equal((await v.page.getByText('One Renamed', { exact: true }).count()) > 0, true);
        assert.equal((await v.page.getByText('Two', { exact: true }).count()) > 0, true);

        dialog = await v.openEdit('One Renamed');
        await nameInput(dialog).fill('One Twice');
        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        assert.equal(v.state.uploads[1].expectedVersion, firstVersion);
        assert.equal(await v.page.locator('[role="dialog"]').count(), 0);
      } finally {
        await v.context.close();
      }
    });
  }
);

test('10. delete removes theme card even when list read fails', runsIfPlaywright, async () => {
  await withBrowser(async (browser) => {
    const v = await openThemePage(browser, {
      one: themeToml('one', 'One'),
      two: themeToml('two', 'Two')
    });
    try {
      v.state.failReads = true;
      await v.deleteTheme('One');
      await waitFor(
        async () =>
          (await v.page.getByText(t('management.themes.notifications.loadFailed')).count()) > 0,
        'loadFailed box missing after delete'
      );
      assert.equal(await v.page.locator('.grid').getByText('One', { exact: true }).count(), 0);
      assert.equal(await v.page.locator('.grid').getByText('Two', { exact: true }).count(), 1);
    } finally {
      await v.context.close();
    }
  });
});

test(
  '11. lost answer retries silently on edit and saves idempotently on create',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') });
      try {
        // Edit with lost answer
        const editDialog = await v.openEdit('Mine');
        await nameInput(editDialog).fill('First Name');
        v.state.loseAnswer = true;
        await editSaveButton(editDialog).click();
        await waitFor(
          async () => (await inlineError(editDialog).count()) === 1,
          'lost answer error missing in edit dialog'
        );
        assert.equal(await editDialog.isVisible(), true);

        await nameInput(editDialog).fill('Second Name');
        await editSaveButton(editDialog).click();
        await editDialog.waitFor({ state: 'hidden' });
        assert.equal(v.state.uploads.length, 3);
        assert.equal(await alertBox(editDialog).count(), 0);
        assert.match(v.state.files.get('mine'), /name = "Second Name"/);

        // Create with lost answer
        const createDialog = await v.openCreate();
        await nameInput(createDialog).fill('Lost Create');
        v.state.loseAnswer = true;
        await createSaveButton(createDialog).click();
        await waitFor(
          async () => (await inlineError(createDialog).count()) === 1,
          'lost answer error missing in create dialog'
        );
        await createSaveButton(createDialog).click();
        await createDialog.waitFor({ state: 'hidden' });
        assert.equal(await v.page.getByText(t('errors.themes.nameTaken')).count(), 0);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '12. held list read does not block closing after edit save or canceling another edit',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') });
      try {
        v.state.holdList = true;
        await v.page
          .locator(`button[aria-label="${t('management.actions.menuLabel')}"]`)
          .first()
          .click();
        await v.page.evaluate(settle);
        await v.page
          .getByText(t('management.themes.refreshThemes'), { exact: true })
          .first()
          .click();
        await waitFor(() => v.state.heldLists.length === 1, 'refresh list read was not held');

        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Edited While Loading');
        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });

        const second = await v.openEdit('Edited While Loading');
        await cancelButton(second).click();
        await second.waitFor({ state: 'hidden' });
        v.state.releaseLists();
      } finally {
        v.state.releaseLists();
        await v.context.close();
      }
    });
  }
);

test(
  '13. file input upload sends neither field and replaces existing theme',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine');
      const replacement = themeToml('mine', 'Replaced File');
      const v = await openThemePage(browser, { mine: initial });
      try {
        await v.page.locator('input[type="file"][accept=".toml"]').setInputFiles({
          name: 'mine.toml',
          mimeType: 'application/toml',
          buffer: Buffer.from(replacement)
        });
        await waitFor(() => v.state.uploads.length === 1, 'file input upload was not sent');
        assert.equal(v.state.uploads[0].expectedVersion, undefined);
        assert.equal(v.state.uploads[0].createOnly, undefined);
        assert.equal(v.state.files.get('mine'), replacement);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '14. editing a deleted theme shows notFound in dialog and does not recreate it',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') });
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Still Typed');
        v.state.files.delete('mine');
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await inlineError(dialog).count()) === 1,
          'notFound error missing in edit dialog'
        );
        assert.equal(
          await inlineError(dialog).textContent(),
          t('errors.themes.notFound', { id: 'mine' })
        );
        assert.equal(await nameInput(dialog).inputValue(), 'Still Typed');
        assert.equal(v.state.files.has('mine'), false);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '15. saving the active custom theme closes dialog and reloads without reading the list first',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { mine: themeToml('mine', 'Mine') }, 'mine');
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Renamed Active');
        const docsBefore = v.state.documents;
        const listGetsBefore = v.state.listGets.length;
        v.state.holdList = true;

        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });
        await waitFor(
          () => v.state.documents > docsBefore,
          'page never reloaded after active theme save'
        );
        const listGetsBetween = v.state.listGets
          .slice(listGetsBefore)
          .filter((entry) => entry.documents === docsBefore);
        assert.equal(listGetsBetween.length, 0);

        v.state.releaseLists();
        assert.equal(
          await showTab(
            v.page,
            'management',
            showing(v.page, `button[aria-label="${t('management.actions.menuLabel')}"]`)
          ),
          true
        );
        await v.page
          .getByText('Renamed Active', { exact: true })
          .first()
          .waitFor({ state: 'visible' });
      } finally {
        v.state.releaseLists();
        await v.context.close();
      }
    });
  }
);

test(
  '16. creating a theme with another name sharing an id keeps both cards and deletes only the new one',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const v = await openThemePage(browser, { '----': themeToml('----', '深海蓝色') });
      try {
        const dialog = await v.openCreate();
        await nameInput(dialog).fill('暗夜森林');
        await createSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });

        assert.deepEqual([...v.state.files.keys()].sort(), ['----', '-----1']);
        assert.equal(
          await v.page.locator('.grid').getByText('深海蓝色', { exact: true }).count(),
          1
        );
        assert.equal(
          await v.page.locator('.grid').getByText('暗夜森林', { exact: true }).count(),
          1
        );

        await v.deleteTheme('暗夜森林');
        assert.deepEqual([...v.state.files.keys()], ['----']);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '17. a theme with a name longer than 50 characters saves, edits and deletes under its 50-char id',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const longName = 'a'.repeat(60);
      const expectedId = 'a'.repeat(50);
      const v = await openThemePage(browser, {});
      try {
        const createDialog = await v.openCreate();
        await nameInput(createDialog).fill(longName);
        await createSaveButton(createDialog).click();
        await createDialog.waitFor({ state: 'hidden' });
        assert.deepEqual([...v.state.files.keys()], [expectedId]);

        const editDialog = await v.openEdit(longName);
        await authorInput(editDialog).fill('Updated Author');
        await editSaveButton(editDialog).click();
        await editDialog.waitFor({ state: 'hidden' });
        assert.equal(v.state.uploads[1].id, expectedId);
        assert.match(v.state.files.get(expectedId), /author = "Updated Author"/);

        await v.deleteTheme(longName);
        assert.deepEqual([...v.state.files.keys()], []);
        assert.equal(await v.page.locator('.grid').getByText(longName, { exact: true }).count(), 0);
      } finally {
        await v.context.close();
      }
    });
  }
);

test(
  '18. editing a theme whose file name differs from its inner id keeps the server id after a refusal',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const initial = themeToml('mine', 'Mine');
      const newer = themeToml('mine', 'Theirs');
      const v = await openThemePage(browser, { 'mine--1-': initial });
      try {
        const dialog = await v.openEdit('Mine');
        await nameInput(dialog).fill('Typed');
        v.state.files.set('mine--1-', newer);
        await editSaveButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 1,
          'refusal alert never appeared'
        );

        await putBackButton(dialog).click();
        await waitFor(
          async () => (await alertBox(dialog).count()) === 0,
          'refusal alert stayed after put back'
        );
        await editSaveButton(dialog).click();
        await dialog.waitFor({ state: 'hidden' });

        assert.equal(v.state.uploads[1].id, 'mine--1-');
        assert.deepEqual([...v.state.files.keys()], ['mine--1-']);
        assert.match(v.state.files.get('mine--1-'), /name = "Typed"/);
      } finally {
        await v.context.close();
      }
    });
  }
);
