import assert from 'node:assert/strict';
import { clientsStore } from './clients-new-nickname.mjs';
import { detail, openClients, pickRow, putBackButton, waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * Management > Clients in the built app: a client's name and description are typed while somebody
 * else changes the same client, so the save is refused and the fields show the newer version. The
 * typed text can be put back and saved, as in the account form. While the fields hold the stored
 * version there is nothing to save, so nothing on the pane speaks of unsaved changes.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const TYPED = { nickname: 'uitest-console', description: 'Next to the TV' };
const NEWER = { nickname: 'renamed-elsewhere', description: 'Upstairs' };

for (const width of [1440, 390])
  browserTest(
    `a client's typed name can be put back after a refused save, at ${width} px`,
    async (browser) => {
      const store = clientsStore();
      const client = store.change(store.desk, {});
      const { context, page } = await openClients(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: store.route
      });
      try {
        await pickRow(page, t, client.nickname);
        const pane = detail(page);
        const field = (key) =>
          pane.getByRole('textbox', { name: t(`management.sections.clients.fields.${key}`) });
        const shown = async () => ({
          nickname: await field('nickname').inputValue(),
          description: await field('description').inputValue()
        });
        const unsaved = pane.getByText(t('management.sections.clients.unsavedChanges'));
        // The bar's button reads Retry after a failed save.
        const save = () =>
          pane.locator('.save-bar').getByRole('button', { name: /^(Save|Retry)$/ });

        await field('nickname').fill(TYPED.nickname);
        await field('description').fill(TYPED.description);
        assert.equal(await unsaved.count(), 1, 'the typed text is not called unsaved');
        store.change(client, NEWER);
        await save().click();
        await pane.locator('.alert').waitFor();
        await page.evaluate(settle);
        assert.deepEqual(await shown(), NEWER, 'the refused save does not show the newer version');

        const wrong = [];
        const text = await pane.innerText();
        for (const claim of [/unsaved changes/i, /check your changes/i])
          if (claim.test(text)) wrong.push(`with no change left the pane says ${claim}`);

        const putBack = putBackButton(pane);
        if ((await putBack.count()) === 0) wrong.push('nothing puts the typed text back');
        else {
          await putBack.click();
          await page.evaluate(settle);
          assert.deepEqual(await shown(), TYPED, 'the typed text did not come back');
          assert.equal(await unsaved.count(), 1, 'the text put back is not called unsaved');
          await save().click();
          await waitFor(
            () => client.nickname === TYPED.nickname,
            'the text put back was never stored'
          );
          await page.evaluate(settle);
          assert.equal(client.description, TYPED.description);
          assert.equal(await pane.locator('.alert').count(), 0, 'the box stayed after the save');
        }
        assert.deepEqual(wrong, [], `after the refused save:\n${wrong.join('\n')}`);
      } finally {
        await context.close();
      }
    }
  );
