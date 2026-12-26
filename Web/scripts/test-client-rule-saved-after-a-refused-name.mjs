import assert from 'node:assert/strict';
import { clientsStore } from './clients-new-nickname.mjs';
import { detail, openClients, pickRow, putBackButton, waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * Management > Clients in the built app: the save of a client's name is refused because somebody
 * else renamed the client, and the box offers the typed name back. The next save changes only the
 * client's traffic rule. It works, so the box and its button leave with it. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const NEWER = 'renamed-elsewhere';
const t = translator('en');

for (const width of [1440, 390])
  browserTest(
    `a saved traffic rule takes the box of the refused name away, at ${width} px`,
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
        const nickname = pane.getByRole('textbox', {
          name: t('management.sections.clients.fields.nickname')
        });
        // The bar's button can read Retry after a failed save.
        const save = () =>
          pane.locator('.save-bar').getByRole('button', { name: /^(Save|Retry)$/ });

        await nickname.fill('uitest-console');
        store.change(client, { nickname: NEWER });
        await save().click();
        await pane.locator('.alert').waitFor();
        await page.evaluate(settle);
        assert.equal(await nickname.inputValue(), NEWER, 'the field does not show the newer name');
        const wrong = [];
        if ((await putBackButton(pane).count()) !== 1)
          wrong.push('the refused save offers no way to put the typed name back');

        await pane
          .getByRole('radio', { name: t('management.sections.clients.modeHide'), exact: true })
          .first()
          .click();
        await save().click();
        await waitFor(
          () => store.rules.find((rule) => rule.ip === client.memberIps[0])?.mode === 'hide',
          'the traffic rule was never stored'
        );
        await page.evaluate(settle);
        if ((await pane.locator('.alert').count()) > 0)
          wrong.push('the box about the refused name stays after the rule was saved');
        assert.deepEqual(wrong, [], wrong.join('\n'));
      } finally {
        await context.close();
      }
    }
  );
