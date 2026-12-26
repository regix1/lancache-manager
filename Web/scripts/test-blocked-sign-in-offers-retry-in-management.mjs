import assert from 'node:assert/strict';
import {
  FREE,
  HELD,
  openIntegrations,
  openWizard,
  PLATFORMS
} from './integration-sign-in-page.mjs';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { answerGet, openTab, waitFor } from './tab-page.mjs';
import { browserTest, settle, translator } from './transpile-module.mjs';

/**
 * A control that starts a sign-in is off because of what the server said last: somebody else signs
 * in, the login is signing out, or the read failed. When the message about the end is lost, the
 * Retry beside the reason asks the server again and turns the control on. In the built app: the
 * cards of Management > Integrations, the container dialog of Schedules, and the API key step of the
 * setup wizard. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const KEY_STATUS = {
  version: 'V2',
  isV2Available: true,
  isV1Available: false,
  hasApiKey: false,
  isFullyOperational: true,
  message: '',
  lastChecked: '2026-12-11T18:05:16Z',
  canManage: true
};
const WIDTHS = [1440, 390];

const retryIn = (part) =>
  part.getByRole('button', { name: t('common.retry'), exact: true }).locator('visible=true');

/** Presses the Retry of `part` once the server is free again, and tells what is wrong, or null. */
const wrongWithRetry = async (page, part, control, free) => {
  assert.equal(await control.isEnabled(), false, 'the control is on while it is blocked');
  if ((await retryIn(part).count()) === 0) return 'no Retry is offered';
  free();
  await retryIn(part).first().click();
  await page.evaluate(settle);
  try {
    await waitFor(() => control.isEnabled(), 'off');
  } catch {
    return 'Retry did not turn the control on';
  }
  return null;
};

/** The sign-in cards: the button that starts a sign-in, by platform. While Steam is held it reads "sign in again". */
const CARDS = {
  Steam: '.steam-integration .mgmt-row__actions button',
  Epic: `button:has-text("${t('management.sections.integrations.epicDaemonStatus.loginButton')}")`,
  Xbox: `button:has-text("${t('management.sections.integrations.xboxDaemonStatus.loginButton')}")`
};

browserTest('a sign-in card offers Retry while somebody else signs in', async (browser) => {
  const wrong = [];
  for (const [platform, selector] of Object.entries(CARDS))
    for (const width of WIDTHS) {
      let status = FREE;
      const { context, page, hub } = await openIntegrations(browser, width, {
        [`GET ${PLATFORMS[platform].status}`]: (route) => route.fulfill({ json: status }),
        'GET /api/steam-api-keys/status': (route) => route.fulfill({ json: KEY_STATUS })
      });
      try {
        const control = page.locator(selector).locator('visible=true').first();
        const card = page
          .locator('.group.themed-border-radius', { has: page.locator(selector) })
          .last();
        await waitFor(() => control.isEnabled(), `${platform}: the sign-in never turned on`);
        const others = await retryIn(card).count();
        assert.equal(others, 0, `${platform}: the card has a Retry for something else`);
        status = HELD;
        hub.send(`${platform}AuthStatusChanged`, {});
        await waitFor(async () => !(await control.isEnabled()), `${platform}: never blocked`);
        const problem = await wrongWithRetry(page, card, control, () => {
          status = FREE;
        });
        if (problem !== null) wrong.push(`${platform}, ${width} px: ${problem}`);
      } finally {
        await context.close();
      }
    }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

const PERSISTENT = '/api/system/prefill/persistent/';
const CONFIG = 'management.schedules.services.scheduledPrefill.config';
const unavailable = (reason) => ({ json: { available: false, account: null, reason } });
/** What the read of the saved login answers while it blocks "Use my saved login", and what the card says. */
const BLOCKED = {
  'somebody else signs in': [
    unavailable('login-in-progress'),
    'errors.integration.loginInProgress'
  ],
  'the login signs out': [
    unavailable('release-in-progress'),
    'errors.integration.releaseInProgress'
  ],
  'the read fails': [{ status: 500, json: {} }, null]
};

browserTest('"Use my saved login" offers Retry beside its reason', async (browser) => {
  const wrong = [];
  for (const [name, [blocked, reason]] of Object.entries(BLOCKED))
    for (const width of WIDTHS) {
      let answer = blocked;
      const stub = {
        ...schedulesAnswers('dark-default'),
        [`${PERSISTENT}list`]: [
          {
            sessionId: 'pc-steam',
            service: 'Steam',
            isRunning: true,
            isAuthenticated: false,
            daemonAuthExpiresAtUtc: null,
            authExpiresAtUtc: null,
            needsRelogin: false,
            activeRunCount: 0,
            runs: []
          }
        ]
      };
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        stored: { 'management-active-section': 'schedules' },
        route: answerGet(`${PERSISTENT}integration-login`, (route) => route.fulfill(answer), stub),
        tab: 'management',
        shown: '.scheduled-prefill-schedule-table__cell--container'
      });
      try {
        await page
          .locator('.scheduled-prefill-schedule-table__row.scheduled-prefill-platform--steam')
          .first()
          .locator('button')
          .first()
          .click();
        const dialog = page.locator('[role=dialog]:visible').first();
        const control = dialog.getByRole('button', {
          name: t(`${CONFIG}.persistentContainers.reuseIntegrationLogin`),
          exact: true
        });
        await control.waitFor();
        await page.evaluate(settle);
        const label = `${name}, ${width} px`;
        if (reason !== null && !(await dialog.innerText()).includes(t(reason)))
          wrong.push(`${label}: the card does not say why`);
        const problem = await wrongWithRetry(page, dialog, control, () => {
          answer = { json: { available: true, account: 'owner', reason: null } };
        });
        if (problem !== null) wrong.push(`${label}: ${problem}`);
      } finally {
        await context.close();
      }
    }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

browserTest('the API key step offers Retry after a failed status read', async (browser) => {
  const wrong = [];
  for (const width of WIDTHS) {
    let answer = { status: 500, json: {} };
    const { context, page, dialog } = await openWizard(
      browser,
      width,
      { 'GET /api/steam-api-keys/status': (route) => route.fulfill(answer) },
      'steam-api-key',
      'input[type="password"]'
    );
    try {
      await dialog.getByText(t('errors.integration.statusUnavailable')).first().waitFor();
      const field = dialog.locator('input[type="password"]');
      const problem = await wrongWithRetry(page, dialog, field, () => {
        answer = { json: KEY_STATUS };
      });
      if (problem !== null) wrong.push(`${width} px: ${problem}`);
    } finally {
      await context.close();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
