import assert from 'node:assert/strict';
import { grafanaAnswers, schedulesAnswers } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { prefillAnswers, prefillHubRoute, session, SESSION_ID } from './prefill-page.mjs';
import { riotLanguages } from './prefill-panel.mjs';
import {
  answers,
  canPress,
  expandAll,
  failed,
  managementCard,
  openTab,
  shownText,
  waitFor
} from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';
import { prefillServiceConfigUrl } from './user-sessions-hook.mjs';

/**
 * Settings of the built app whose read is still out, or has failed: the page names no value that
 * nobody has read, and no prefill starts without the limits the read brings. Needs a build and
 * `PLAYWRIGHT_PATH`.
 */

const { PREFILL_SERVICES } = await import(prefillServiceConfigUrl);

const t = translator('en');
const WIDTH = 1440;
const SCHEDULED = 'management.schedules.services.scheduledPrefill.config';

const DEFAULTS = '/api/system/prefill-defaults';
const GAME = { appId: '10', name: 'Harbor Quest' };
/** The saved settings, each other than what the page starts with. */
const SAVED = {
  operatingSystems: ['windows'],
  maxConcurrency: '4',
  maxThreadLimit: null,
  autoMaxConcurrency: 8,
  mode: 'incremental',
  languages: ['de_DE']
};
/** What the page starts with, in the words its fields show. */
const START_VALUES = [
  t('ui.multiSelect.allSelected'),
  t('prefill.settings.threads.autoPlain'),
  riotLanguages.shownLanguageName('en')
];
/** What the run of each start button asks for, beside the limits. */
const ASKS = {
  prefill: { appIds: [GAME.appId] },
  'prefill-all': { all: true },
  'prefill-recent': { recent: true },
  'prefill-recent-purchased': { recentlyPurchased: true },
  'prefill-top': { top: 50 }
};

/** The Prefill page of a signed-in `service`, its settings read held, and the runs it asked for. */
const openPrefill = async (browser, service) => {
  const path = `/api/${service.serviceBasePath}/sessions/${SESSION_ID}`;
  const base = prefillAnswers();
  const serve = server({
    ...base,
    '/api/auth/status': { ...base['/api/auth/status'], [service.sessionEnabledField]: true },
    '/api/prefill-admin/cache': [],
    [DEFAULTS]: SAVED,
    [`${path}/games`]: [GAME],
    [`${path}/runs`]: []
  });
  const posts = {
    [`${path}/cache-status`]: { upToDateAppIds: [], outdatedAppIds: [], unknownAppIds: [] },
    [`${path}/selected-apps`]: { message: 'Apps selected', count: 1 },
    [`${path}/prefill`]: { success: true, runId: 'run-1' }
  };
  const runs = [];
  const answer = (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    if (request.method() !== 'POST' || !posts[pathname]) return serve(route);
    if (pathname === `${path}/prefill`) runs.push(request.postDataJSON());
    return route.fulfill({ json: posts[pathname] });
  };
  const held = heldRoute(answer, { hold: under(DEFAULTS) });
  const opened = await openTab(browser, {
    width: WIDTH,
    language: 'en',
    stored: { 'lancache-selected-service': service.id },
    tab: 'prefill',
    shown: '.prefill-log-card',
    route: prefillHubRoute(service.hubPath.slice(1), held.route, {
      GetMySessions: [session()],
      GetSelectedAppsStatusAsync: {
        totalDownloadSize: 5000,
        apps: [{ ...GAME, downloadSize: 5000, isUpToDate: false }]
      }
    })
  });
  return { ...opened, runs, release: () => held.release(answer) };
};

const buttonOf = (page, command) =>
  page.getByRole('button', { name: t(`prefill.commands.${command}.label`) }).first();

/** Picks the one game of the library, as the button that prefills the picked games needs one. */
const pickGame = async (page) => {
  await buttonOf(page, 'select-apps').click();
  const dialog = page.locator('[role="dialog"]');
  await dialog.getByText(GAME.name, { exact: true }).first().click();
  await dialog.getByRole('button', { name: t('prefill.gameSelection.saveSelection') }).click();
  await dialog.waitFor({ state: 'detached' });
};

/** Presses the start button of `command` and confirms it; returns what the page then sent. */
const start = async (page, runs, command) => {
  const sent = runs.length;
  const button = buttonOf(page, command);
  await waitFor(() => canPress(button), `${command} cannot be pressed`);
  await button.click();
  const confirm = command === 'prefill' ? 'startDownload' : 'yesContinue';
  const dialog = page.locator('[role="dialog"]');
  await dialog.getByRole('button', { name: t(`prefill.confirm.${confirm}`) }).click();
  await waitFor(() => runs.length > sent, `${command} sent no run`);
  await dialog.waitFor({ state: 'detached' });
  return runs.at(-1);
};

browserTest(
  'the Prefill page names no setting and starts no run before it has read the settings',
  async (browser) => {
    assert.ok(PREFILL_SERVICES.length > 0, 'no prefill service was found');
    const wrong = [];
    for (const service of PREFILL_SERVICES) {
      const { context, page, runs, release } = await openPrefill(browser, service);
      const check = async (when, command) => {
        const { operatingSystems, maxConcurrency, ...asked } = await start(page, runs, command);
        const name = `${service.id}, ${command}`;
        assert.deepEqual(asked, ASKS[command], `${name} asks for something else`);
        const limits = { operatingSystems, maxConcurrency };
        if (JSON.stringify(limits) !== '{"operatingSystems":["windows"],"maxConcurrency":4}')
          wrong.push(`${name}: pressed ${when}, the run went out with ${JSON.stringify(limits)}`);
      };
      try {
        await buttonOf(page, 'prefill-all').waitFor();
        await page.evaluate(settle);
        const words = (await page.locator('.cmd-center').evaluate(shownText)).split('\n');
        const picked = await page
          .locator('.cmd-center')
          .getByRole('radio', { checked: true })
          .allInnerTexts();
        for (const value of [...words.filter((word) => START_VALUES.includes(word)), ...picked])
          wrong.push(`${service.id}: shows "${value}" before the settings are read`);

        if (await canPress(buttonOf(page, 'select-apps'))) await pickGame(page);
        for (const command of service.prefillCommands) {
          if (!(await canPress(buttonOf(page, command)))) continue;
          wrong.push(`${service.id}, ${command}: can be pressed before the settings are read`);
          await check('before the read', command);
        }

        const early = runs.length;
        await release();
        await page
          .locator('.cmd-center')
          .getByText(t(`prefill.settings.threads.${SAVED.maxConcurrency}.label`), { exact: true })
          .first()
          .waitFor();
        assert.equal(runs.length, early, `${service.id}: a run started by itself after the read`);
        // Without a picked game the button for the picked games stays off.
        if (!(await canPress(buttonOf(page, 'prefill')))) await pickGame(page);
        for (const command of service.prefillCommands) await check('after the read', command);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  }
);

browserTest(
  'the Grafana card names no refresh rate and no game count before it has read them',
  async (browser) => {
    const wrong = [];
    const read = grafanaAnswers();
    const serve = server({ ...answers(), ...read });
    for (const ending of ['answered', 'failed']) {
      const held = heldRoute(serve, { hold: under('/api/metrics/') });
      const { context, page } = await openTab(browser, {
        width: WIDTH,
        language: 'en',
        stored: { 'management-active-section': 'integrations' },
        tab: 'management',
        shown: '.management-nav-container',
        route: held.route
      });
      try {
        await expandAll(page);
        const card = managementCard(page, 'management.grafana.title');
        /** What the card shows between the texts of the keys `from` and `to`. */
        const between = (text, from, to) =>
          (text.split(t(`management.grafana.${from}`))[1] ?? '').split(
            t(`management.grafana.${to}`)
          )[0];
        /** What each of the two settings shows after its own description. */
        const values = async () => {
          const text = await card.evaluate(shownText);
          return {
            'Data Refresh Rate': between(text, 'dataRefreshRateDesc', 'scrapeIntervalRate'),
            'Top Games Exported': between(text, 'topGamesDesc', 'prometheusConfig')
          };
        };
        const check = async (when) => {
          await page.evaluate(settle);
          for (const [setting, value] of Object.entries(await values()))
            if (/\d/.test(value)) wrong.push(`${setting} shows "${value.trim()}" ${when}`);
        };
        await card.getByText(t('management.grafana.dataRefreshRate'), { exact: true }).waitFor();
        await check('while its read is out');
        if (ending === 'failed') {
          await held.release(failed);
          await card.locator('.alert').first().waitFor();
          await check('after its read failed');
        } else {
          await held.release(serve);
          const rate = t('management.grafana.dataRefresh.label', {
            seconds: read['/api/metrics/interval'].interval
          });
          await card.getByText(rate, { exact: true }).first().waitFor();
          const shown = await values();
          assert.match(shown['Data Refresh Rate'], new RegExp(rate));
          assert.match(
            shown['Top Games Exported'],
            new RegExp(
              t('management.grafana.gameCount.label', {
                games: read['/api/metrics/game-limit'].gameLimit
              })
            )
          );
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual([...new Set(wrong)], [], wrong.join('\n'));
  }
);

browserTest(
  'Container settings names no login duration before it has read it or after the read failed',
  async (browser) => {
    const wrong = [];
    const VALIDITY = '/api/system/prefill/persistent/validity';
    const days = 90;
    const serve = server({ ...schedulesAnswers('dark-default'), [VALIDITY]: { days } });
    for (const ending of ['answered', 'failed']) {
      const held = heldRoute(serve, { hold: under(VALIDITY) });
      const { context, page } = await openTab(browser, {
        width: WIDTH,
        language: 'en',
        stored: { 'management-active-section': 'schedules' },
        tab: 'management',
        shown: '.scheduled-prefill-schedule-table__cell--container',
        route: held.route
      });
      try {
        const entry = page
          .locator('.am-dropdown')
          .getByRole('button', { name: t(`${SCHEDULED}.actions.sharedSettings`), exact: true });
        for (const menu of await page
          .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
          .all()) {
          await menu.click();
          await page.evaluate(settle);
          if (await entry.count()) break;
          await page.keyboard.press('Escape');
          await page.evaluate(settle);
        }
        await entry.click();
        const dialog = page.locator('[role="dialog"]');
        const label = t(`${SCHEDULED}.settings.persistentValidityLabel`);
        await dialog.getByText(label, { exact: true }).waitFor();
        const shown = async () => {
          await page.evaluate(settle);
          return dialog
            .getByLabel(label, { exact: true })
            .locator('visible=true')
            .evaluateAll((fields) => fields.map((field) => field.value).join(''));
        };
        const before = await shown();
        if (before !== '') wrong.push(`the field shows "${before}" while its read is out`);
        if (ending === 'failed') {
          await held.release(failed);
          await dialog.locator('.alert').first().waitFor();
          const after = await shown();
          if (after !== '') wrong.push(`the field shows "${after}" after its read failed`);
        } else {
          await held.release(serve);
          await waitFor(
            async () => (await shown()) === String(days),
            `the field never showed the ${days} days that were read`
          );
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual([...new Set(wrong)], [], wrong.join('\n'));
  }
);
