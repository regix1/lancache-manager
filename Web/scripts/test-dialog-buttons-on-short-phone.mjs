import assert from 'node:assert/strict';
import test from 'node:test';
import { makeStub } from './count-dialog-harness.mjs';
import { openRemoveDialog, readFooter, scrollDialogToTop } from './remove-dialog-page.mjs';
import { answerRequest, answers, expandAll, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Dialogs outside the remove dialogs whose bodies are taller than a short phone, opened in the
// built app (run `npm run build` first) at 320x568. With the dialog body at its top, the row
// holding the dialog's buttons must end on screen and every button must take a tap at its center,
// so a person can answer the dialog without first scrolling it. The body scrolls; the buttons stay.

const t = translator('en');
const PHONE = { width: 320, height: 568 };
const PHONE_390 = { width: 390, height: 844 };

const openSteamKeyDialog = async (browser, route = undefined) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'integrations' },
    route:
      route ??
      server({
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
    shown: `button:has-text("${t('management.gameDetection.expandAll')}")`
  });
  // The Steam card opens collapsed and draws its Configure button only once it expands.
  await expandAll(opened.page);
  await opened.page
    .getByRole('button', { name: t('management.steamWebApi.configureApiKey'), exact: true })
    .click();
  await opened.page.locator('[role="dialog"]').waitFor();
  return opened;
};

const openEvent = async (browser) => {
  const opened = await openTab(browser, {
    width: PHONE.width,
    language: 'en',
    // The server refuses to create an event and says why.
    route: answerRequest(
      'POST',
      '/api/events',
      (route) => route.fulfill({ status: 500, json: { error: 'save failed' } }),
      { ...answers(), '/api/events': [] }
    ),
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
      await opened.page.evaluate(settle);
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
    open: (browser) => openSteamKeyDialog(browser),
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
            await scrollDialogToTop(page, dialog);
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

const assertResultVisibleAndFocusKept = async (page, dialog, expectedButtonLabel, step) => {
  const alert = dialog.locator('.alert[role="alert"]').last();
  await alert.waitFor({ state: 'visible' });
  await page.evaluate(settle);
  const measured = await alert.evaluate((alertEl, label) => {
    const bodyEl = alertEl.closest('.modal-body-scroll')?.querySelector('.csb-viewport');
    const alertRect = alertEl.getBoundingClientRect();
    const bodyRect = bodyEl?.getBoundingClientRect();
    const points = [
      [alertRect.left + 16, alertRect.top + 8],
      [(alertRect.left + alertRect.right) / 2, (alertRect.top + alertRect.bottom) / 2],
      [(alertRect.left + alertRect.right) / 2, alertRect.bottom - 8]
    ];
    const hits = points.map(([x, y]) => {
      const hit = globalThis.document.elementFromPoint(x, y);
      return hit !== null && alertEl.contains(hit);
    });
    const activeText = (globalThis.document.activeElement?.textContent ?? '').trim();
    return {
      alertTop: alertRect.top,
      alertBottom: alertRect.bottom,
      bodyTop: bodyRect?.top ?? 0,
      bodyBottom: bodyRect?.bottom ?? 0,
      innerHeight: globalThis.innerHeight,
      hits,
      activeText,
      matchesLabel: activeText === label,
      text: (alertEl.textContent ?? '').trim()
    };
  }, expectedButtonLabel);
  assert.ok(
    measured.alertTop >= measured.bodyTop - 0.5 &&
      measured.alertBottom <= measured.bodyBottom + 0.5 &&
      measured.alertTop >= 0 &&
      measured.alertBottom <= measured.innerHeight + 0.5,
    `${step}: result alert is cut off in the dialog body: ${JSON.stringify(measured)}`
  );
  assert.ok(
    measured.hits.every(Boolean),
    `${step}: result alert hit test failed: ${JSON.stringify(measured)}`
  );
  assert.ok(
    measured.matchesLabel,
    `${step}: focus moved away from "${expectedButtonLabel}" to "${measured.activeText}"`
  );
  return measured.text;
};

test(
  'Steam Web API key dialog keeps results on screen at 390 px and enables Save only outside refused tests',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const answersQueue = {
        test: [],
        save: []
      };
      const keyStatus = {
        version: 'V1NoKey',
        isV2Available: false,
        isV1Available: false,
        hasApiKey: false,
        isFullyOperational: false,
        message: '',
        lastChecked: '2026-11-11T18:05:16Z',
        canManage: true
      };
      const base = server({ ...makeStub(), '/api/steam-api-keys/status': keyStatus });
      const route = async (reqRoute) => {
        const request = reqRoute.request();
        const { pathname } = new URL(request.url());
        if (pathname === '/api/steam-api-keys/status/refresh') {
          return reqRoute.fulfill({ json: keyStatus });
        }
        if (request.method() === 'POST' && pathname === '/api/steam-api-keys/test') {
          const next = answersQueue.test.shift();
          assert.ok(next, 'unexpected extra POST /api/steam-api-keys/test');
          return reqRoute.fulfill(next);
        }
        if (request.method() === 'POST' && pathname === '/api/steam-api-keys') {
          const next = answersQueue.save.shift();
          assert.ok(next, 'unexpected extra POST /api/steam-api-keys');
          return reqRoute.fulfill(next);
        }
        return base(reqRoute);
      };

      const opened = await openSteamKeyDialog(browser, route);
      try {
        const { page } = opened;
        await page.setViewportSize(PHONE_390);
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), PHONE_390.width);

        const dialog = page.locator('[role="dialog"]').last();
        const keyInput = dialog.locator('input[type="password"]');
        const testButton = dialog.getByRole('button', {
          name: t('modals.steamWebApi.actions.testConnection'),
          exact: true
        });
        const saveButton = dialog.getByRole('button', {
          name: t('modals.steamWebApi.actions.saveApiKey'),
          exact: true
        });

        await keyInput.fill('placeholder-steam-key');

        // 1. Test fails with hostUnreachable: whole result visible, focus stays on Test, Save stays enabled.
        answersQueue.test.push({
          status: 503,
          json: {
            error: 'Could not reach api.steampowered.com.',
            stageKey: 'errors.http.hostUnreachable',
            context: { host: 'api.steampowered.com' }
          }
        });
        await scrollDialogToTop(page, dialog);
        await testButton.focus();
        await testButton.click();
        const testUnreachableText = await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.testConnection'),
          'Test hostUnreachable'
        );
        assert.ok(
          testUnreachableText.includes('api.steampowered.com'),
          `Test hostUnreachable missing host: ${testUnreachableText}`
        );
        assert.equal(
          await saveButton.isDisabled(),
          false,
          'Save must stay enabled after unreachable Test'
        );

        // 2. Save fails with hostUnreachable: whole result visible, focus stays on Save, Save stays enabled.
        answersQueue.save.push({
          status: 503,
          json: {
            error: 'Could not reach api.steampowered.com.',
            stageKey: 'errors.http.hostUnreachable',
            context: { host: 'api.steampowered.com' }
          }
        });
        await scrollDialogToTop(page, dialog);
        await saveButton.focus();
        await saveButton.click();
        const saveUnreachableText = await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.saveApiKey'),
          'Save hostUnreachable'
        );
        assert.ok(
          saveUnreachableText.includes(t('signalr.steamWebApi.keySaveFailed')),
          `Save hostUnreachable missing title: ${saveUnreachableText}`
        );
        assert.equal(
          await saveButton.isDisabled(),
          false,
          'Save must stay enabled after unreachable Save'
        );

        // 3. Test fails with serversBusy: Save stays enabled.
        answersQueue.test.push({
          status: 503,
          json: {
            error: 'Steam servers busy.',
            stageKey: 'errors.steam.serversBusy'
          }
        });
        await scrollDialogToTop(page, dialog);
        await testButton.focus();
        await testButton.click();
        await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.testConnection'),
          'Test serversBusy'
        );
        assert.equal(
          await saveButton.isDisabled(),
          false,
          'Save must stay enabled after serversBusy Test'
        );

        // 4. Test returns refused (200 { valid: false }): Save turns off.
        answersQueue.test.push({ status: 200, json: { valid: false } });
        await scrollDialogToTop(page, dialog);
        await testButton.focus();
        await testButton.click();
        const refusedText = await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.testConnection'),
          'Test refused'
        );
        assert.ok(
          refusedText.includes(t('management.steamWebApi.test.invalid')),
          `Refused Test text mismatch: ${refusedText}`
        );
        assert.equal(
          await saveButton.isDisabled(),
          true,
          'Save must be disabled after refused Test'
        );

        // 5. Editing the key enables Save again.
        await keyInput.fill('placeholder-steam-key-2');
        assert.equal(await saveButton.isDisabled(), false, 'Editing key must re-enable Save');

        // 6. Refused Test followed by a non-refusal Test (serversBusy) re-enables Save without editing.
        answersQueue.test.push({ status: 200, json: { valid: false } });
        await testButton.click();
        await page.waitForFunction(() => {
          const buttons = [...globalThis.document.querySelectorAll('[role="dialog"] button')];
          const save = buttons.find((el) => (el.textContent ?? '').trim() === 'Save API Key');
          return Boolean(save?.disabled);
        });
        answersQueue.test.push({
          status: 503,
          json: {
            error: 'Steam servers busy.',
            stageKey: 'errors.steam.serversBusy'
          }
        });
        await scrollDialogToTop(page, dialog);
        await testButton.focus();
        await testButton.click();
        await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.testConnection'),
          'Test serversBusy after refusal'
        );
        assert.equal(
          await saveButton.isDisabled(),
          false,
          'Save must re-enable when a later Test fails without a refusal'
        );

        // 7. Save fails with serversBusy: Save stays enabled.
        answersQueue.save.push({
          status: 503,
          json: {
            error: 'Steam servers busy.',
            stageKey: 'errors.steam.serversBusy'
          }
        });
        await scrollDialogToTop(page, dialog);
        await saveButton.focus();
        await saveButton.click();
        await assertResultVisibleAndFocusKept(
          page,
          dialog,
          t('modals.steamWebApi.actions.saveApiKey'),
          'Save serversBusy'
        );
        assert.equal(
          await saveButton.isDisabled(),
          false,
          'Save must stay enabled after serversBusy Save'
        );

        assert.equal(answersQueue.test.length, 0, 'unconsumed test answers');
        assert.equal(answersQueue.save.length, 0, 'unconsumed save answers');
      } finally {
        await opened.context.close();
      }
    });
  }
);

test(
  'Event dialog scrolls its error into view on repeated failures at 390x568 without moving focus',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const opened = await openEvent(browser);
      try {
        const { page } = opened;
        await page.setViewportSize({ width: 390, height: 568 });
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 390);
        const dialog = page.locator('[role="dialog"]').last();
        const nameInput = dialog.locator('input[type="text"]');
        const createButton = dialog.locator('button[type="submit"]');
        const createLabel = t('events.modal.actions.create');
        const scrollToEnd = async () => {
          await dialog.locator('.modal-body-scroll .csb-viewport').evaluate((el) => {
            el.scrollTop = el.scrollHeight;
          });
          await page.evaluate(settle);
        };

        await nameInput.fill('');
        for (const attempt of [1, 2]) {
          await scrollToEnd();
          await createButton.focus();
          await createButton.click();
          const text = await assertResultVisibleAndFocusKept(
            page,
            dialog,
            createLabel,
            `no-name failure ${attempt}`
          );
          assert.ok(
            text.includes(t('events.modal.errors.nameRequired')),
            `no-name failure ${attempt} text mismatch: ${text}`
          );
        }

        await nameInput.fill('Winter LAN');
        for (const attempt of [1, 2]) {
          await scrollToEnd();
          await createButton.focus();
          await createButton.click();
          const text = await assertResultVisibleAndFocusKept(
            page,
            dialog,
            createLabel,
            `refused failure ${attempt}`
          );
          assert.ok(
            text.includes(t('events.modal.errors.saveFailed')),
            `refused failure ${attempt} text mismatch: ${text}`
          );
        }
      } finally {
        await opened.context.close();
      }
    });
  }
);
