import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openRemoveDialog, readFooter } from './remove-dialog-page.mjs';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Dialogs outside the remove dialogs whose bodies are taller than a short phone, opened in the
// built app (run `npm run build` first) at 320x568. With the dialog body at its top, the row
// holding the dialog's buttons must end on screen and every button must take a tap at its center,
// so a person can answer the dialog without first scrolling it. The body scrolls; the buttons stay.

const t = translator('en');
const PHONE = { width: 320, height: 568 };

const openEvent = async (browser) => {
  const opened = await openTab(browser, {
    width: PHONE.width,
    language: 'en',
    route: server({ ...answers(), '/api/events': [] }),
    tab: 'events',
    shown: `button:has-text("${t('events.newEventShort')}")`
  });
  await opened.page
    .locator(`button:has-text("${t('events.newEventShort')}")`)
    .first()
    .click();
  await opened.page.locator('[role="dialog"]').waitFor();
  return opened;
};

const DIALOGS = [
  {
    name: 'Create Event',
    open: openEvent,
    labels: [t('actions.cancel'), t('events.modal.actions.create')]
  },
  {
    name: 'the start time picker over Create Event',
    open: async (browser) => {
      const opened = await openEvent(browser);
      // The start field shows the start time as "<date> at <hh:mm>".
      await opened.page
        .locator('[role="dialog"] button', { hasText: /\d{1,2}:\d{2}/ })
        .first()
        .click();
      await opened.page.locator('[role="dialog"]').nth(1).waitFor();
      return opened;
    },
    labels: [t('common.dateTimePicker.now'), t('common.apply')]
  },
  {
    name: 'the custom time range picker',
    open: async (browser) => {
      const opened = await openTab(browser, {
        width: PHONE.width,
        language: 'en',
        route: server(answers()),
        tab: 'dashboard',
        shown: 'button[aria-label="Time Range"]'
      });
      await opened.page.locator('button[aria-label="Time Range"]:visible').first().click();
      await opened.page
        .getByText(t('common.timeFilter.options.custom.label'), { exact: true })
        .first()
        .click();
      await opened.page.locator('[role="dialog"]').waitFor();
      return opened;
    },
    labels: [t('common.clear'), t('common.apply')]
  },
  {
    name: 'Full Scan Required',
    open: (browser) =>
      openRemoveDialog(
        browser,
        server({
          ...makeStub(),
          '/api/system/schedules': [
            {
              key: 'depotMapping',
              intervalHours: 1,
              runOnStartup: false,
              isRunning: false,
              lastRunUtc: null,
              nextRunUtc: null,
              notificationMode: 'manual',
              notificationDisplayMode: 'card',
              notificationDisplayModeOverridden: false,
              supportsNotifications: true,
              pendingFullScan: { changeGap: 9053, estimatedAppsToScan: 2468 }
            }
          ]
        }),
        (page) => page.evaluate(() => globalThis.dispatchEvent(new Event('show-full-scan-modal')))
      ),
    labels: [t('common.cancel')]
  },
  {
    name: 'Configure Steam Web API Key',
    open: async (browser) => {
      const expandAll = `button:has-text("${t('management.gameDetection.expandAll')}")`;
      const opened = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'integrations' },
        route: server({
          ...makeStub(),
          '/api/steam-api-keys/status': {
            version: 'V1NoKey',
            isV2Available: false,
            isV1Available: false,
            hasApiKey: false,
            isFullyOperational: false,
            message: '',
            lastChecked: '2026-11-11T18:05:16Z',
            canManage: true
          }
        }),
        tab: 'management',
        shown: expandAll
      });
      // The Steam card opens collapsed and draws its Configure button only once it expands.
      await opened.page.locator(expandAll).first().click();
      await opened.page.evaluate(settle);
      await opened.page
        .getByRole('button', { name: t('management.steamWebApi.configureApiKey'), exact: true })
        .click();
      await opened.page.locator('[role="dialog"]').waitFor();
      return opened;
    },
    labels: [
      t('common.cancel'),
      t('modals.steamWebApi.actions.testConnection'),
      t('modals.steamWebApi.actions.saveApiKey')
    ]
  }
];

test(
  'dialogs taller than a short phone keep their buttons on screen while their body scrolls',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async (context) => {
    await withBrowser(async (browser) => {
      // Each dialog is its own subtest, so one dialog's failure still runs the others.
      for (const { name, open, labels } of DIALOGS) {
        await context.test(name, async () => {
          const opened = await open(browser);
          try {
            const { page } = opened;
            await page.setViewportSize(PHONE);
            await page.evaluate(settle);
            const dialog = page.locator('[role="dialog"]').last();
            // The dialog opens with its body at the top; hold it there for every scroll owner.
            await dialog.evaluate((element) => {
              for (const owner of [element, ...element.querySelectorAll('*')]) {
                owner.scrollTop = 0;
              }
            });
            await page.evaluate(settle);
            const where = `${name} at ${PHONE.width}x${PHONE.height}`;
            assert.equal(
              await page.evaluate(() => globalThis.innerWidth),
              PHONE.width,
              `${where}: page is not the asked width`
            );
            const seen = await readFooter(dialog, labels);
            assert.ok(seen.buttonsFound, `${where}: the dialog shows ${labels.join(', ')}`);
            assert.ok(
              seen.rowBottom <= seen.innerHeight + 0.5 && seen.tappable.every(Boolean),
              `${where}: the ${labels.join(', ')} row ends below the screen or under other content with the dialog body at its top, so it cannot be tapped without scrolling: ${JSON.stringify(seen)}`
            );
            assert.ok(
              seen.bodyScrolls,
              `${where}: the dialog body holds no more than it shows, so the check never met a scrolling body`
            );
          } finally {
            await opened.context.close();
          }
        });
      }
    });
  }
);
