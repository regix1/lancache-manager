import assert from 'node:assert/strict';
import { adminAnswers } from './live-refetch-harness.mjs';
import { answerRequest, openTab } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

// Management > Data of the built app (run `npm run build` first). A download and the log entries it
// was built from are one record: with only one of them cleared, reading the logs again counts the
// bytes twice, or skips every line and leaves the history empty. So one click picks both, one click
// drops both, and the dialog says that a download whose lines are gone from the logs stays gone.
// Runs only with PLAYWRIGHT_PATH set.

const t = translator('en');
const LOG_ENTRIES = t('management.sections.data.tables.logEntries.label');
const DOWNLOADS = t('management.sections.data.tables.downloads.label');
const PAIR = [LOG_ENTRIES, DOWNLOADS];
const NOT_COMING_BACK = /do not come back/gi;

const openTableList = async (browser, sent) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'data' },
    route: answerRequest(
      'DELETE',
      '/api/database/tables',
      (route) => {
        sent.push(route.request().postDataJSON().tables);
        return route.fulfill({
          status: 202,
          json: { message: 'started', operationId: 'reset-1', status: 'running' }
        });
      },
      adminAnswers
    ),
    tab: 'management',
    shown: `text=${t('management.sections.data.databaseManagement')}`
  });
  await opened.page
    .getByRole('button', { name: t('management.sections.data.databaseManagement') })
    .first()
    .click();
  await opened.page.locator('.db-table-item').first().waitFor();
  await opened.page.evaluate(settle);
  return opened;
};

const tableBox = (page, label) =>
  page
    .locator('.db-table-item', {
      has: page.locator('.db-table-item-head > .font-medium').getByText(label, { exact: true })
    })
    .locator('input');

/** The labels of every ticked table. */
const ticked = (page) =>
  page
    .locator('.db-table-item')
    .evaluateAll((items) =>
      items
        .filter((item) => item.querySelector('input').checked)
        .map((item) => item.querySelector('.db-table-item-head > .font-medium').textContent)
    );

/** Presses Clear Selected Tables, confirms, and answers what the dialog and its button said. */
const clearSelected = async (page) => {
  await page
    .getByRole('button', { name: t('management.sections.data.clearSelected'), exact: true })
    .click();
  const dialog = page.getByRole('dialog');
  await dialog.waitFor();
  await page.evaluate(settle);
  const text = await dialog.innerText();
  const confirm = dialog.getByRole('button', { name: /^Clear \d+ Tables?$/ });
  const button = (await confirm.innerText()).trim();
  await confirm.click();
  await dialog.waitFor({ state: 'detached' });
  return { text, button };
};

browserTest('one click ticks or unticks Log Entries and Downloads together', async (browser) => {
  const { context, page } = await openTableList(browser, []);
  try {
    const wrong = new Set();
    for (const first of PAIR) {
      for (const second of PAIR) {
        await tableBox(page, first).click();
        const afterTick = await ticked(page);
        if (afterTick.join() !== PAIR.join()) {
          wrong.add(`a click on ${first} ticked only: ${afterTick.join(', ')}`);
          for (const label of PAIR) await tableBox(page, label).setChecked(true);
        }
        await tableBox(page, second).click();
        const afterUntick = await ticked(page);
        if (afterUntick.length > 0) {
          wrong.add(
            `with both ticked, a click on ${second} left ticked: ${afterUntick.join(', ')}`
          );
          for (const label of PAIR) await tableBox(page, label).setChecked(false);
        }
      }
    }
    assert.deepEqual([...wrong], []);
  } finally {
    await context.close();
  }
});

browserTest('both tables are cleared, and the dialog says what stays gone', async (browser) => {
  const wrong = [];
  for (const label of PAIR) {
    const sent = [];
    const { context, page } = await openTableList(browser, sent);
    try {
      await tableBox(page, label).click();
      const { text, button } = await clearSelected(page);
      const asked = sent.map((tables) => [...tables].sort().join());
      if (asked.join(' and ') !== 'Downloads,LogEntries')
        wrong.push(`a click on ${label} asked the server to clear ${asked.join(' and ')}`);
      if (button !== 'Clear 2 Tables') wrong.push(`a click on ${label}: the button says ${button}`);
      const said = text.match(NOT_COMING_BACK)?.length ?? 0;
      if (said !== 1)
        wrong.push(
          `a click on ${label}: the dialog says ${said} times that downloads whose lines are no longer in the logs do not come back`
        );
    } finally {
      await context.close();
    }
  }
  assert.deepEqual(wrong, []);
});

browserTest('a table outside the pair is ticked and cleared alone', async (browser) => {
  const sent = [];
  const { context, page } = await openTableList(browser, sent);
  try {
    const events = t('management.sections.data.tables.events.label');
    await tableBox(page, events).click();
    assert.deepEqual(await ticked(page), [events]);
    const { text } = await clearSelected(page);
    assert.deepEqual(sent, [['Events']]);
    assert.doesNotMatch(text, NOT_COMING_BACK);
  } finally {
    await context.close();
  }
});
