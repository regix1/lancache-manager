import assert from 'node:assert/strict';
import test from 'node:test';

import {
  openCustomDialog,
  openPrefillDialog,
  openSchedules,
  schedulesAnswers
} from './live-refetch-harness.mjs';
import {
  answerRequest,
  isFocused,
  pickOption,
  putBackButton,
  refuseSave,
  waitFor,
  waitForDialogClosed
} from './tab-page.mjs';
import { server, settle, stripNulls, translator, withBrowser } from './transpile-module.mjs';

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const PREFILL_BASE = 'management.schedules.services.scheduledPrefill.config';
const CUSTOM_BASE = 'management.schedules.customSchedule';
const SERVICE_KEY = 'cacheReconciliation';
const SERVICE_NAME = t(`management.schedules.services.${SERVICE_KEY}.displayName`);
const PREFILL_SAVE = t(`${PREFILL_BASE}.actions.save`);
const CUSTOM_OPTION = t(`${CUSTOM_BASE}.optionLabel`);
const CUSTOM_SAVED = t(`${CUSTOM_BASE}.savedLabel`);
const CUSTOM_SAVE = t(`${CUSTOM_BASE}.save`);
const CUSTOM_CANCEL = t(`${CUSTOM_BASE}.cancel`);
const CLOSE_LABEL = t('common.close');
const CHANGED_TITLE = t('common.changedElsewhere.title');
const CHANGED_MESSAGE = t('common.changedElsewhere.message');
const PUT_BACK_LABEL = t('common.changedElsewhere.putBack');
const NOW_INTERVAL_KEY = `${CUSTOM_BASE}.nowInterval`;

function makeConfigCopy(stub) {
  return structuredClone(stub['/api/system/schedules/scheduledPrefill/config']);
}

function syncScheduleRows(stub, config) {
  stub['/api/system/schedules/scheduledPrefill/schedule'] = stub[
    '/api/system/schedules/scheduledPrefill/schedule'
  ].map((row) => {
    const key = row.serviceId.charAt(0).toLowerCase() + row.serviceId.slice(1);
    const match = config[key]?.schedules.find((item) => item.id === row.scheduleId);
    if (!match) return row;
    return {
      ...row,
      name: match.name,
      enabled: match.enabled,
      intervalHours: match.intervalHours,
      customSchedule: match.customSchedule ?? null
    };
  });
}

function serviceTrigger(page) {
  return page
    .locator('.schedule-row, tr')
    .filter({ hasText: SERVICE_NAME })
    .locator('.schedule-cell-interval .ed-trigger')
    .first();
}

function prefillRowTrigger(page) {
  return page
    .locator('.scheduled-prefill-schedule-table__row')
    .filter({ hasText: 'Steam nightly' })
    .first()
    .locator('.schedule-interval-picker .ed-trigger');
}

async function clickAlertButton(dialog) {
  await putBackButton(dialog).click();
  await dialog.page().evaluate(settle);
}

async function setNumberInput(input, value) {
  await input.fill(String(value));
  await input.blur();
  await input.page().evaluate(settle);
}

test(
  '1: prefill dialog refuses stale save, shows newer record, puts typed name back, saves with newer expected',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      const newer = { ...initial, name: 'Steam weekend', intervalHours: 6 };
      let stored = structuredClone(newer);
      config.steam.schedules[0] = structuredClone(newer);
      syncScheduleRows(stub, config);
      const stubOpened = schedulesAnswers('dark-default');
      const openedConfig = makeConfigCopy(stubOpened);
      const sent = [];
      let refused = false;

      const base = server(stubOpened);
      const route = async (handled) => {
        const request = handled.request();
        const url = new URL(request.url()).pathname;
        if (request.method() === 'GET' && url === '/api/system/schedules/scheduledPrefill/config') {
          return handled.fulfill({ json: stripNulls(refused ? config : openedConfig) });
        }
        if (
          request.method() === 'PUT' &&
          url === `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`
        ) {
          const body = request.postDataJSON();
          sent.push(body);
          if (
            body.expected?.name !== stored.name ||
            body.expected?.intervalHours !== stored.intervalHours
          ) {
            refused = true;
            return refuseSave(handled, stored);
          }
          const fields = { ...body };
          delete fields.expected;
          stored = { ...stored, ...fields };
          config.steam.schedules[0] = structuredClone(stored);
          return handled.fulfill({ json: stripNulls(config) });
        }
        return base(handled);
      };

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        const save = dialog.getByRole('button', { name: PREFILL_SAVE, exact: true });
        await nameInput.fill('Steam LAN');
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        await page.evaluate(settle);

        assert.equal(await page.locator('[role="dialog"]').count(), 1);
        assert.equal(await nameInput.inputValue(), 'Steam weekend');
        assert.equal(await dialog.locator('[role="alert"]').count(), 1);
        assert.match(await dialog.locator('[role="alert"]').innerText(), new RegExp(CHANGED_TITLE));
        assert.match(
          await dialog.locator('[role="alert"]').innerText(),
          new RegExp(CHANGED_MESSAGE)
        );
        assert.equal(
          await dialog.locator('[role="alert"] button', { hasText: PUT_BACK_LABEL }).count(),
          1
        );

        await clickAlertButton(dialog);
        assert.equal(await dialog.locator('[role="alert"]').count(), 0);
        assert.equal(await nameInput.inputValue(), 'Steam LAN');
        assert.equal(await isFocused(save), true);

        await save.click();
        await waitForDialogClosed(page, 0);
        assert.equal(sent.length, 2);
        assert.equal(sent[0].expected.name, initial.name);
        assert.equal(sent[0].expected.intervalHours, initial.intervalHours);
        assert.equal(sent[1].expected.name, 'Steam weekend');
        assert.equal(sent[1].expected.intervalHours, 6);
        assert.equal(stored.name, 'Steam LAN');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '2: prefill dialog keeps typing made while a refused save is in flight',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      const newer = { ...initial, name: 'Steam weekend', intervalHours: 6 };
      const gate = Promise.withResolvers();
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`,
        async (handled) => {
          sent.push(handled.request().postDataJSON());
          await gate.promise;
          return refuseSave(handled, newer);
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        const save = dialog.getByRole('button', { name: PREFILL_SAVE, exact: true });
        await nameInput.fill('Steam first');
        await save.click();
        await waitFor(() => sent.length > 0, 'the save was not sent');
        await nameInput.fill('Steam typed later');
        gate.resolve();
        await dialog.locator('[role="alert"]').waitFor();
        await clickAlertButton(dialog);
        assert.equal(await nameInput.inputValue(), 'Steam typed later');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '3: prefill dialog shows a fresh box when changed a second time after put-back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      const v2 = { ...initial, name: 'Second' };
      const v3 = { ...initial, name: 'Third' };
      let stored = v2;

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`,
        async (handled) => {
          const body = handled.request().postDataJSON();
          if (body.expected?.name !== stored.name) {
            const current = stored;
            stored = v3;
            return refuseSave(handled, current);
          }
          return handled.fulfill({ json: stripNulls(config) });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        const save = dialog.getByRole('button', { name: PREFILL_SAVE, exact: true });
        await nameInput.fill('Mine');
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        await clickAlertButton(dialog);
        assert.equal(await nameInput.inputValue(), 'Mine');

        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        assert.equal(await nameInput.inputValue(), 'Third');
        await clickAlertButton(dialog);
        assert.equal(await nameInput.inputValue(), 'Mine');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '4: prefill dialog keeps typed values and same expected after 500 error',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`,
        async (handled) => {
          sent.push(handled.request().postDataJSON());
          return handled.fulfill({
            status: 500,
            json: { error: 'boom', message: 'Database unavailable' }
          });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        const save = dialog.getByRole('button', { name: PREFILL_SAVE, exact: true });
        await nameInput.fill('Steam retry');
        await save.click();
        await dialog.locator('[role="alert"]').waitFor({ timeout: 5000 });
        assert.equal(await nameInput.inputValue(), 'Steam retry');
        assert.equal(await dialog.locator('[role="alert"] button').count(), 0);

        await save.click();
        await waitFor(() => sent.length >= 2, 'the second save was not sent');
        await page.waitForTimeout(300);
        assert.equal(sent.length, 2);
        assert.ok(sent[0].expected, 'first save sends expected');
        assert.deepEqual(sent[1].expected, sent[0].expected);
        assert.equal(await nameInput.inputValue(), 'Steam retry');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '5: prefill dialog handles lost answer without showing box when null fields are omitted',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      let stored = structuredClone(initial);
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`,
        async (handled) => {
          const body = handled.request().postDataJSON();
          sent.push(body);
          if (sent.length === 1) {
            const fields = { ...body };
            delete fields.expected;
            stored = { ...stored, ...fields };
            return handled.abort('failed');
          }
          if (body.expected?.name !== stored.name) {
            return refuseSave(handled, stored);
          }
          const fields = { ...body };
          delete fields.expected;
          stored = { ...stored, ...fields };
          config.steam.schedules[0] = structuredClone(stored);
          return handled.fulfill({ json: stripNulls(config) });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        const save = dialog.getByRole('button', { name: PREFILL_SAVE, exact: true });
        await nameInput.fill('Lost name');
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        await nameInput.fill('Final name');
        await save.click();
        await waitForDialogClosed(page, 0);

        assert.equal(sent.length, 3);
        assert.equal(sent[0].name, 'Lost name');
        assert.equal(sent[1].name, 'Final name');
        assert.equal(sent[2].name, 'Final name');
        assert.equal(sent[2].expected.name, 'Lost name');
        assert.equal(stored.name, 'Final name');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '6: closing prefill dialog after refusal and reopening shows newer record with no box',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const config = makeConfigCopy(stub);
      const initial = structuredClone(config.steam.schedules[0]);
      const newer = { ...initial, name: 'Steam weekend', intervalHours: 6 };
      const base = server(stub);

      const route = async (handled) => {
        const request = handled.request();
        const url = new URL(request.url()).pathname;
        if (
          request.method() === 'PUT' &&
          url === `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${initial.id}`
        ) {
          config.steam.schedules[0] = structuredClone(newer);
          return refuseSave(handled, newer);
        }
        if (request.method() === 'GET' && url === '/api/system/schedules/scheduledPrefill/config') {
          return handled.fulfill({ json: stripNulls(config) });
        }
        return base(handled);
      };

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        let dialog = await openPrefillDialog(page, t);
        const nameInput = dialog.locator('input[type="text"]').first();
        await nameInput.fill('Mine');
        await dialog.getByRole('button', { name: PREFILL_SAVE, exact: true }).click();
        await dialog.locator('[role="alert"]').waitFor();
        await dialog.getByRole('button', { name: CLOSE_LABEL, exact: true }).click();
        await waitForDialogClosed(page, 0);

        dialog = await openPrefillDialog(page, t);
        assert.equal(await dialog.locator('[role="alert"]').count(), 0);
        assert.equal(
          await dialog.locator('input[type="text"]').first().inputValue(),
          'Steam weekend'
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '7: service custom dialog refuses stale save, shows newer schedule, puts typed back, saves with newer expected',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const initialCustom = { expression: '0 2 * * *', timeZoneId: 'UTC' };
      const newerCustom = { expression: '0 5 * * *', timeZoneId: 'UTC' };
      const row = stub['/api/system/schedules'].find((s) => s.key === SERVICE_KEY);
      row.customSchedule = structuredClone(initialCustom);
      let stored = { intervalHours: row.intervalHours, customSchedule: newerCustom };
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/${SERVICE_KEY}/customSchedule`,
        async (handled) => {
          const body = handled.request().postDataJSON();
          sent.push(body);
          if (body.expected?.customSchedule?.expression !== stored.customSchedule?.expression) {
            return refuseSave(handled, stored);
          }
          stored = { intervalHours: stored.intervalHours, customSchedule: body.customSchedule };
          row.customSchedule = body.customSchedule;
          return handled.fulfill({ status: 204 });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_SAVED);
        const hourInput = dialog.locator('.custom-schedule-time input').first();
        const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
        await setNumberInput(hourInput, 8);
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();

        assert.equal(await page.locator('[role="dialog"]').count(), 1);
        assert.equal(await hourInput.inputValue(), '5');
        assert.equal(await dialog.locator('[role="alert"]').count(), 1);
        assert.equal(
          await dialog.locator('[role="alert"] button', { hasText: PUT_BACK_LABEL }).count(),
          1
        );

        await clickAlertButton(dialog);
        assert.equal(await dialog.locator('[role="alert"]').count(), 0);
        assert.equal(await hourInput.inputValue(), '8');
        assert.equal(await isFocused(save), true);

        await save.click();
        await waitForDialogClosed(page, 0);
        assert.equal(sent.length, 2);
        assert.equal(sent[0].expected.customSchedule.expression, '0 2 * * *');
        assert.equal(sent[1].expected.customSchedule.expression, '0 5 * * *');
        assert.equal(stored.customSchedule.expression, '0 8 * * *');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '8: custom dialog without newer custom schedule shows plain alert with formatted interval label',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const cases = [
        { hours: 6, label: t('management.schedules.intervals.every6Hours') },
        { hours: 0, label: t('management.schedules.intervals.disabled') },
        { hours: -1, label: t('management.schedules.intervals.startupOnly') },
        { hours: 0.75, label: t('management.schedules.everyNMinutes', { count: 45 }) }
      ];
      for (const item of cases) {
        const stub = schedulesAnswers('dark-default');
        const row = stub['/api/system/schedules'].find((s) => s.key === SERVICE_KEY);
        row.customSchedule = { expression: '0 2 * * *', timeZoneId: 'UTC' };
        let stored = { intervalHours: item.hours, customSchedule: null };

        const route = answerRequest(
          'PUT',
          `/api/system/schedules/${SERVICE_KEY}/customSchedule`,
          async (handled) => {
            const body = handled.request().postDataJSON();
            if (
              body.expected?.customSchedule !== null ||
              body.expected?.intervalHours !== stored.intervalHours
            ) {
              return refuseSave(handled, stored);
            }
            stored = { intervalHours: stored.intervalHours, customSchedule: body.customSchedule };
            return handled.fulfill({ status: 204 });
          },
          stub
        );

        const { context, page } = await openSchedules(browser, { route });
        page.setDefaultTimeout(5000);
        try {
          const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_SAVED);
          const hourInput = dialog.locator('.custom-schedule-time input').first();
          const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
          await setNumberInput(hourInput, 9);
          await save.click();
          await dialog.locator('[role="alert"]').waitFor();
          assert.equal(await dialog.locator('[role="alert"] button').count(), 0);
          assert.equal(
            await dialog.locator('[role="alert"]').innerText(),
            t(NOW_INTERVAL_KEY, { interval: item.label })
          );
          assert.equal(await hourInput.inputValue(), '9');
          assert.equal(await save.isEnabled(), true);
          await save.click();
          await waitForDialogClosed(page, 0);
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  '9: row without custom schedule whose interval changed shows nowInterval wording without saying removed',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const route = answerRequest(
        'PUT',
        `/api/system/schedules/${SERVICE_KEY}/customSchedule`,
        async (handled) => refuseSave(handled, { intervalHours: 6 }),
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_OPTION);
        await dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true }).click();
        await dialog.locator('[role="alert"]').waitFor();
        const text = await dialog.locator('[role="alert"]').innerText();
        assert.equal(
          text,
          t(NOW_INTERVAL_KEY, { interval: t('management.schedules.intervals.every6Hours') })
        );
        assert.equal(text.toLowerCase().includes('removed'), false);
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '10: prefill row keeps newer intervalHours after refusal and after lost answer',
  runsIfPlaywright,
  async () => {
    for (const lostAnswer of [false, true]) {
      await withBrowser(async (browser) => {
        const stub = schedulesAnswers('dark-default');
        const config = makeConfigCopy(stub);
        const initialCustom = { expression: '0 2 * * *', timeZoneId: 'UTC' };
        const newerCustom = { expression: '0 4 * * *', timeZoneId: 'UTC' };
        config.steam.schedules[0].intervalHours = 24;
        config.steam.schedules[0].customSchedule = structuredClone(initialCustom);
        syncScheduleRows(stub, config);
        const sent = [];
        let stored = { intervalHours: 6, customSchedule: newerCustom };

        const route = answerRequest(
          'PUT',
          `/api/system/schedules/scheduledPrefill/services/Steam/schedules/${config.steam.schedules[0].id}/timing`,
          async (handled) => {
            const body = handled.request().postDataJSON();
            sent.push(body);
            if (lostAnswer && sent.length === 1) {
              stored = { intervalHours: 6, customSchedule: body.customSchedule };
              return handled.abort('failed');
            }
            if (
              body.expected?.intervalHours !== stored.intervalHours ||
              body.expected?.customSchedule?.expression !== stored.customSchedule?.expression
            ) {
              return refuseSave(handled, stored);
            }
            stored = { intervalHours: body.intervalHours, customSchedule: body.customSchedule };
            config.steam.schedules[0].intervalHours = stored.intervalHours;
            config.steam.schedules[0].customSchedule = stored.customSchedule;
            return handled.fulfill({ json: stripNulls(config) });
          },
          stub
        );

        const { context, page } = await openSchedules(browser, { route });
        page.setDefaultTimeout(5000);
        try {
          const dialog = await openCustomDialog(page, prefillRowTrigger(page), CUSTOM_SAVED);
          const hourInput = dialog.locator('.custom-schedule-time input').first();
          const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
          await setNumberInput(hourInput, 7);
          await save.click();
          if (lostAnswer) {
            await dialog.locator('[role="alert"]').waitFor();
            await save.click();
            await waitForDialogClosed(page, 0);
            assert.equal(sent.at(-1).intervalHours, 6);
            assert.equal(sent.at(-1).customSchedule.expression, '0 7 * * *');
          } else {
            await dialog.locator('[role="alert"]').waitFor();
            await clickAlertButton(dialog);
            await save.click();
            await waitForDialogClosed(page, 0);
            assert.equal(sent.at(-1).intervalHours, 6);
            assert.equal(sent.at(-1).customSchedule.expression, '0 7 * * *');
          }
        } finally {
          await context.close();
        }
      });
    }
  }
);

test(
  '11: custom dialog keeps error inside with no popup after 500 and lets Save retry after list refetch',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      let listReads = 0;
      const sent = [];
      const base = server(stub);

      const route = async (handled) => {
        const request = handled.request();
        const url = new URL(request.url()).pathname;
        if (request.method() === 'GET' && url === '/api/system/schedules') {
          listReads += 1;
          return handled.fulfill({ json: stripNulls(stub['/api/system/schedules']) });
        }
        if (
          request.method() === 'PUT' &&
          url === `/api/system/schedules/${SERVICE_KEY}/customSchedule`
        ) {
          sent.push(request.postDataJSON());
          return handled.fulfill({
            status: 500,
            json: { error: 'boom', message: 'Save exploded' }
          });
        }
        return base(handled);
      };

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const readsBefore = listReads;
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_OPTION);
        const hourInput = dialog.locator('.custom-schedule-time input').first();
        const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
        await setNumberInput(hourInput, 11);
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        await waitFor(() => listReads > readsBefore, 'the schedule list was not read again');
        assert.ok(listReads > readsBefore, 'schedule list was read again after failed save');
        assert.equal(await page.locator('[role="dialog"]').count(), 1);
        assert.equal(
          await page.evaluate(
            () =>
              [...globalThis.document.querySelectorAll('[role="alert"]')].filter(
                (el) => !el.closest('[role="dialog"]')
              ).length
          ),
          0
        );
        assert.equal(await hourInput.inputValue(), '11');
        assert.equal(await save.isEnabled(), true);
        await save.click();
        await waitFor(() => sent.length >= 2, 'the second save was not sent');
        await page.waitForTimeout(300);
        assert.equal(sent.length, 2);
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '12: custom dialog ignores close gestures and keeps fields editable while saving on both rows',
  runsIfPlaywright,
  async () => {
    for (const kind of ['service', 'prefill']) {
      await withBrowser(async (browser) => {
        const stub = schedulesAnswers('dark-default');
        const config = makeConfigCopy(stub);
        const gate = Promise.withResolvers();
        const sent = [];
        const base = server(stub);

        const route = async (handled) => {
          const request = handled.request();
          const url = new URL(request.url()).pathname;
          if (request.method() === 'PUT' && url.startsWith('/api/system/schedules/')) {
            sent.push(request.postDataJSON());
            await gate.promise;
            if (kind === 'service') return handled.fulfill({ status: 204 });
            return handled.fulfill({ json: stripNulls(config) });
          }
          return base(handled);
        };

        const { context, page } = await openSchedules(browser, { route });
        page.setDefaultTimeout(5000);
        try {
          const trigger = kind === 'service' ? serviceTrigger(page) : prefillRowTrigger(page);
          const dialog = await openCustomDialog(page, trigger, CUSTOM_OPTION);
          const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
          await save.click();
          await waitFor(() => sent.length > 0, 'the save was not sent');

          await dialog.getByRole('button', { name: CLOSE_LABEL, exact: true }).click();
          await page.keyboard.press('Escape');
          await page.mouse.click(5, 5);
          await dialog.getByRole('button', { name: CUSTOM_CANCEL, exact: true }).click();
          await save.click({ force: true });
          await page.waitForTimeout(200);

          assert.equal(await page.locator('[role="dialog"]').count(), 1);
          assert.equal(sent.length, 1);
          const disabledInputs = await dialog.locator('input:disabled').count();
          assert.equal(disabledInputs, 0);
          const saveBusy = await save.evaluate(
            (el) =>
              el.getAttribute('aria-busy') === 'true' ||
              Boolean(el.querySelector('.loading-spinner, [role="status"], svg'))
          );
          assert.equal(saveBusy, true);

          gate.resolve();
          await waitForDialogClosed(page, 0);
        } finally {
          await context.close();
        }
      });
    }
  }
);

test(
  '13: custom dialog without window handles lost answer with no box and closes',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      let stored = null;
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/${SERVICE_KEY}/customSchedule`,
        async (handled) => {
          const body = handled.request().postDataJSON();
          sent.push(body);
          if (sent.length === 1) {
            stored = { intervalHours: 24, customSchedule: stripNulls(body.customSchedule) };
            return handled.abort('failed');
          }
          if (body.expected?.customSchedule?.expression !== stored?.customSchedule?.expression) {
            return refuseSave(handled, stored);
          }
          stored = { intervalHours: 24, customSchedule: stripNulls(body.customSchedule) };
          return handled.fulfill({ status: 204 });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_OPTION);
        const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();
        await save.click();
        await waitForDialogClosed(page, 0);

        assert.equal(sent.length, 3);
        assert.equal(await page.locator('[role="dialog"] [role="alert"] button').count(), 0);
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '14: custom schedule without window leaves Save disabled when null window fields are omitted',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const row = stub['/api/system/schedules'].find((s) => s.key === SERVICE_KEY);
      row.customSchedule = { expression: '0 2 * * *', timeZoneId: 'UTC' };
      stub['/api/system/schedules'] = stripNulls(stub['/api/system/schedules']);

      const { context, page } = await openSchedules(browser, { route: server(stub) });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_SAVED);
        const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
        assert.equal(await save.isEnabled(), false);
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '15: hand-written cron with window preserves window on open, refusal, and put-back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const initial = {
        expression: '0 3 22 2 *',
        timeZoneId: 'UTC',
        windowStart: '22:00',
        windowEnd: '06:00'
      };
      const newer = {
        expression: '0 5 22 2 *',
        timeZoneId: 'UTC',
        windowStart: '21:00',
        windowEnd: '07:00'
      };
      const row = stub['/api/system/schedules'].find((s) => s.key === SERVICE_KEY);
      row.customSchedule = structuredClone(initial);
      const sent = [];

      const route = answerRequest(
        'PUT',
        `/api/system/schedules/${SERVICE_KEY}/customSchedule`,
        async (handled) => {
          sent.push(handled.request().postDataJSON());
          if (sent.length === 1) {
            return refuseSave(handled, { intervalHours: row.intervalHours, customSchedule: newer });
          }
          return handled.fulfill({ status: 204 });
        },
        stub
      );

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const dialog = await openCustomDialog(page, serviceTrigger(page), CUSTOM_SAVED);
        const save = dialog.getByRole('button', { name: CUSTOM_SAVE, exact: true });
        const windowInputs = dialog.locator('.custom-schedule-time input');
        assert.equal(await windowInputs.count(), 6);
        assert.equal(await windowInputs.nth(0).inputValue(), '22');
        assert.equal(await windowInputs.nth(2).inputValue(), '6');
        assert.equal(await save.isEnabled(), false);

        await dialog.locator('.custom-schedule-advanced-toggle').click();
        await page.evaluate(settle);
        const hourCron = dialog.locator('.custom-schedule-cron-input').nth(1);
        await hourCron.fill('4');
        await save.click();
        await dialog.locator('[role="alert"]').waitFor();

        assert.equal(await hourCron.inputValue(), '5');
        assert.equal(await windowInputs.nth(0).inputValue(), '21');
        assert.equal(await windowInputs.nth(2).inputValue(), '7');

        await clickAlertButton(dialog);
        assert.equal(await hourCron.inputValue(), '4');
        assert.equal(await windowInputs.nth(0).inputValue(), '22');
        assert.equal(await windowInputs.nth(2).inputValue(), '6');

        await save.click();
        await waitForDialogClosed(page, 0);
        assert.equal(sent[1].customSchedule.expression, '0 4 22 2 *');
        assert.equal(sent[1].customSchedule.windowStart, '22:00');
        assert.equal(sent[1].customSchedule.windowEnd, '06:00');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '16: custom dialog inside prefill dialog closes immediately, sends nothing, and updates form label',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const puts = [];
      const base = server(stub);

      const route = async (handled) => {
        const request = handled.request();
        if (request.method() === 'PUT') puts.push(request.url());
        return base(handled);
      };

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const prefillDialog = await openPrefillDialog(page, t);
        const trigger = prefillDialog.locator('.schedule-interval-picker .ed-trigger');
        const customDialog = await openCustomDialog(page, trigger, CUSTOM_OPTION);
        await customDialog.getByRole('button', { name: CUSTOM_SAVE, exact: true }).click();
        await waitForDialogClosed(page, 1);
        assert.equal(puts.length, 0);
        assert.match(await trigger.innerText(), new RegExp(CUSTOM_SAVED));
      } finally {
        await context.close();
      }
    });
  }
);

test(
  '17: interval pick sends no expected field on service and prefill rows',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const stub = schedulesAnswers('dark-default');
      const row = stub['/api/system/schedules'].find((s) => s.key === SERVICE_KEY);
      row.customSchedule = { expression: '0 2 * * *', timeZoneId: 'UTC' };
      const config = makeConfigCopy(stub);
      config.steam.schedules[0].customSchedule = { expression: '0 2 * * *', timeZoneId: 'UTC' };
      syncScheduleRows(stub, config);
      const puts = [];
      const base = server(stub);

      const route = async (handled) => {
        const request = handled.request();
        const url = new URL(request.url()).pathname;
        if (request.method() === 'PUT' && url.startsWith('/api/system/schedules/')) {
          puts.push({ url, body: request.postDataJSON() });
          if (url.endsWith('/timing')) return handled.fulfill({ json: stripNulls(config) });
          return handled.fulfill({ status: 204 });
        }
        return base(handled);
      };

      const { context, page } = await openSchedules(browser, { route });
      page.setDefaultTimeout(5000);
      try {
        const every6 = t('management.schedules.intervals.every6Hours');
        await pickOption(page, serviceTrigger(page), every6);
        await waitFor(() => puts.length >= 1, 'the service interval save was not sent');
        await pickOption(page, prefillRowTrigger(page), every6);
        await waitFor(
          () => puts.some((put) => put.url.endsWith('/timing')),
          'the prefill interval save was not sent'
        );
        await page.waitForTimeout(200);

        assert.ok(puts.length >= 2);
        for (const put of puts) {
          assert.equal('expected' in put.body, false, `${put.url} must not carry expected`);
        }
      } finally {
        await context.close();
      }
    });
  }
);
