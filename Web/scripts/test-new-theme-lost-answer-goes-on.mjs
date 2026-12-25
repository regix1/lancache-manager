import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import {
  descriptionInput,
  editSaveButton,
  nameOf,
  openThemePage,
  themeToml
} from './stored-theme-files.mjs';
import { waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * A new theme, or the copy of a community theme, whose save was stored but got no answer. The next
 * Save stores the newest text on that same theme, and a theme somebody else changed meanwhile is
 * still not written over.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const nameInput = (dialog) => dialog.locator('input[type="text"]').first();
const createSaveButton = (dialog) =>
  dialog.getByRole('button', { name: t('modals.theme.create.saveButton') });
const message = (dialog) => dialog.locator('p[role="alert"]');
const descriptionOf = (toml) => /^description = "(.*)"$/m.exec(toml)?.[1];

/** The open create dialog with a name and a first description. */
const startTheme = async (v) => {
  const dialog = await v.openCreate();
  await nameInput(dialog).fill('My theme');
  await descriptionInput(dialog).fill('one');
  return dialog;
};

/** Presses Save, whose upload is stored and gets no answer, and waits for the message. */
const saveWithoutAnswer = async (v, dialog, button) => {
  v.state.loseAnswer = true;
  await button(dialog).click();
  await waitFor(async () => (await message(dialog).count()) === 1, 'the lost save says nothing');
  assert.equal(await dialog.isVisible(), true);
};

/** Presses Create while its answer is held, types `text` meanwhile, and lets the answer come. */
const typeDuringCreate = async (v, dialog, text) => {
  const answer = deferred();
  v.state.uploadHold = answer;
  await createSaveButton(dialog).click();
  await waitFor(() => v.state.uploads.length === 1, 'the create was not sent');
  await descriptionInput(dialog).fill(text);
  v.state.uploadHold = null;
  answer.resolve();
  await waitFor(
    async () => (await createSaveButton(dialog).getAttribute('aria-disabled')) === null,
    'the create never ended'
  );
  await v.page.evaluate(settle);
  assert.equal(await dialog.isVisible(), true, 'the dialog closed over the newer text');
};

const onThemePage = (files, run) => async () => {
  await withBrowser(async (browser) => {
    const v = await openThemePage(browser, files);
    try {
      await run(v);
    } finally {
      await v.context.close();
    }
  });
};

test(
  'a second save that lost its answer is taken over by the next Save',
  runsIfPlaywright,
  onThemePage({}, async (v) => {
    const dialog = await startTheme(v);
    await typeDuringCreate(v, dialog, 'two');
    await saveWithoutAnswer(v, dialog, createSaveButton);
    await descriptionInput(dialog).fill('three');
    await createSaveButton(dialog).click();
    await dialog.waitFor({ state: 'hidden' });
    assert.deepEqual([...v.state.files.values()].map(descriptionOf), ['three']);
  })
);

for (const { name, reached } of [
  { name: 'was stored', reached: true },
  { name: 'never arrived', reached: false }
]) {
  test(
    `a create without an answer that ${name} goes on with the changed text and name`,
    runsIfPlaywright,
    onThemePage({}, async (v) => {
      const dialog = await startTheme(v);
      if (!reached) {
        await v.page.route('**/api/themes/upload', (route) => route.abort('failed'), { times: 1 });
        await createSaveButton(dialog).click();
        await waitFor(
          async () => (await message(dialog).count()) === 1,
          'the failure is not shown'
        );
      } else await saveWithoutAnswer(v, dialog, createSaveButton);
      await descriptionInput(dialog).fill('two');
      await saveWithoutAnswer(v, dialog, createSaveButton);
      await nameInput(dialog).fill('Other name');
      await descriptionInput(dialog).fill('three');
      await createSaveButton(dialog).click();
      await dialog.waitFor({ state: 'hidden' });
      const stored = [...v.state.files.values()];
      assert.deepEqual(stored.map(nameOf), ['Other name']);
      assert.deepEqual(stored.map(descriptionOf), ['three']);
    })
  );
}

test(
  'a stored theme that somebody else changed meanwhile is not written over',
  runsIfPlaywright,
  async () => {
    const theirs = themeToml('my-theme', 'My theme', { description: 'Theirs' });
    await onThemePage({}, async (v) => {
      const dialog = await startTheme(v);
      await saveWithoutAnswer(v, dialog, createSaveButton);
      v.state.files.set('my-theme', theirs);
      await descriptionInput(dialog).fill('two');
      await createSaveButton(dialog).click();
      await dialog.getByText(t('errors.themes.nameTaken'), { exact: true }).waitFor();
      assert.deepEqual([...v.state.files.values()], [theirs]);
    })();
    await onThemePage({}, async (v) => {
      const dialog = await startTheme(v);
      await typeDuringCreate(v, dialog, 'two');
      await saveWithoutAnswer(v, dialog, createSaveButton);
      v.state.files.set('my-theme', theirs);
      for (let press = 0; press < 2; press += 1) {
        await createSaveButton(dialog).click();
        await dialog.getByText(t('common.changedElsewhere.title'), { exact: true }).waitFor();
      }
      assert.equal(await descriptionInput(dialog).inputValue(), 'two');
      assert.deepEqual([...v.state.files.values()], [theirs]);
    })();
  }
);

test(
  'a copy of a community theme that lost its answer goes on with the changed text',
  runsIfPlaywright,
  onThemePage({ neon: themeToml('neon', 'Neon', { isCommunityTheme: true }) }, async (v) => {
    const dialog = await v.openEdit('Neon');
    for (const text of ['one', 'two']) {
      await descriptionInput(dialog).fill(text);
      await saveWithoutAnswer(v, dialog, editSaveButton);
    }
    await descriptionInput(dialog).fill('three');
    await editSaveButton(dialog).click();
    await dialog.waitFor({ state: 'hidden' });
    assert.deepEqual([...v.state.files.keys()], ['neon', 'neon-custom']);
    assert.equal(descriptionOf(v.state.files.get('neon')), 'Description A');
    assert.equal(descriptionOf(v.state.files.get('neon-custom')), 'three');
  })
);
