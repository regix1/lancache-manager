import assert from 'node:assert/strict';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { heldRoute } from './loading-pieces-harness.mjs';
import {
  adminName,
  answerGet,
  answers,
  canPress,
  detail,
  expandAll,
  failed,
  GUEST_SESSION,
  openTab,
  openUsers,
  pickOption,
  pickRow,
  settingRow,
  waitFor,
  withGuest
} from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';
import { prefillServiceConfigUrl } from './user-sessions-hook.mjs';

/**
 * Settings of Users, Schedules, Display Preferences and the header clock while their read is out,
 * or after it failed. Every saved value here differs from the one the page starts with, so a start
 * value on screen or in a save is one nobody stored. Needs a build and `PLAYWRIGHT_PATH`.
 */

const { PREFILL_SERVICES } = await import(prefillServiceConfigUrl);

const t = translator('en');
const WIDTH = 1440;
const ON = t('common.on');
const OFF = t('common.off');
const NO_LIMIT = t('user.guest.prefill.maxThreads.noLimit');
const ALL_FORMATS = t('ui.multiSelect.allSelected');
const threads = (count) => t('user.guest.prefill.maxThreads.threadsCount_other', { count });
const hours = (count) => t(`user.guest.prefillDurationOptions.${count}`);

const GUEST_DEFAULTS = '/api/system/default-guest-preferences';
const PREFILL_READS = PREFILL_SERVICES.map((service) => service.guestConfigPath);
/** The stored guest prefill row of every service. */
const PREFILL_ROW = { enabledByDefault: true, durationHours: 3, maxThreadCount: 4 };
const savedPrefill = Object.fromEntries(PREFILL_READS.map((path) => [path, PREFILL_ROW]));
const savedGuestDefaults = {
  ...answers()[GUEST_DEFAULTS],
  sharpCorners: true,
  disableTooltips: true,
  showDatasourceLabels: false,
  showClientNicknames: true,
  allowedTimeFormats: ['server-24h']
};

/** The server of `stub` with the reads of `paths` held until `end` answers them or lets them fail. */
const heldReads = (stub, paths, serve = server(stub)) => {
  const hold = (url, request) => request.method() === 'GET' && paths.includes(url.pathname);
  const held = heldRoute(serve, { hold });
  const endings = {
    answered: serve,
    failed: (route) => {
      const request = route.request();
      return hold(new URL(request.url()), request) ? failed(route) : serve(route);
    }
  };
  return { route: held.route, end: (ending) => held.release(endings[ending]) };
};

/** Fails with every problem in `wrong`, each named once although both endings meet it. */
const assertNone = (wrong) => {
  const problems = [...new Set(wrong)];
  assert.deepEqual(problems, [], problems.join('\n'));
};

/** Runs in the page: what each drawn switch and dropdown in `rows` shows as its value. */
const shownValues = (rows) =>
  rows
    .flatMap((row) => [...row.querySelectorAll('button')])
    .filter((button) => button.checkVisibility({ opacityProperty: true, visibilityProperty: true }))
    .flatMap((button) => {
      if (button.matches('.ed-trigger, .msd-trigger'))
        return [button.innerText.trim().split('\n').at(-1)];
      if (!button.matches('.rounded-full')) return [];
      // A switch paints the half that is on.
      return [...button.children]
        .filter((half) => globalThis.getComputedStyle(half).backgroundColor !== 'rgba(0, 0, 0, 0)')
        .map((half) => half.innerText.trim());
    });

const serviceRow = (page, service) =>
  page.locator('.split-view-detail .users-svc', {
    has: page.locator('.users-svc__name').getByText(service.displayName, { exact: true })
  });
const errorBox = (page) => page.locator('.split-view-detail .alert').locator('visible=true');

/**
 * Follows the read of the settings in `group` on the page `open` shows: while it is out and after
 * it failed no setting shows its start value, and after an answer each shows the saved one.
 * `group.settings` holds by name where a setting is, its start values and its saved values, and
 * `group.told` waits until the page says that the read failed.
 */
const followRead = async (browser, group, wrong) => {
  for (const ending of ['answered', 'failed']) {
    const { route, end } = heldReads(group.stub, group.paths);
    const { context, page } = await group.open(browser, route);
    try {
      const check = async (when) => {
        await page.evaluate(settle);
        for (const [name, { row, start }] of Object.entries(group.settings))
          for (const value of await row(page).evaluateAll(shownValues))
            if (start.includes(value)) wrong.push(`${name} shows "${value}" ${when}`);
      };
      await check('while its read is out');
      await end(ending);
      if (ending === 'failed') {
        await group.told(page, wrong);
        await check('after its read failed');
        continue;
      }
      for (const [name, { row, saved }] of Object.entries(group.settings)) {
        const savedShown = async () => {
          const shown = await row(page).evaluateAll(shownValues);
          return saved.every((value) => shown.includes(value));
        };
        await waitFor(savedShown, `${name} never showed the saved ${saved.join(', ')}`);
      }
    } finally {
      await context.close();
    }
  }
};

/**
 * Opens Users on `route` and picks the list row `title`, whose pane is there once the setting `key`
 * is drawn. A pane that waits as a whole for a held read draws no setting, so the wait has an end.
 */
const openPaneOf = async (browser, route, title, key) => {
  const opened = await openUsers(browser, { width: WIDTH, language: 'en', route });
  await pickRow(opened.page, t, title);
  await settingRow(opened.page, t, key)
    .locator('visible=true')
    .waitFor({ timeout: 5000 })
    .catch(() => null);
  return opened;
};
const openGuestAccess = (browser, route) =>
  openPaneOf(
    browser,
    route,
    t('activeSessions.access.title'),
    'user.panes.prefs.newGuestsCanSignIn'
  );
const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';

browserTest(
  'Guest access names no guest setting before it has read it or after the read failed',
  async (browser) => {
    assert.ok(PREFILL_SERVICES.length > 0, 'no prefill service was found');
    const wrong = [];
    const row = (key, start, saved) => ({
      row: (page) => settingRow(page, t, key),
      start: [start],
      saved: [saved]
    });
    const pane = {
      stub: { ...answers(), ...savedPrefill, [GUEST_DEFAULTS]: savedGuestDefaults },
      open: openGuestAccess,
      told: (page) => errorBox(page).first().waitFor()
    };
    await followRead(
      browser,
      {
        ...pane,
        paths: PREFILL_READS,
        settings: Object.fromEntries(
          PREFILL_SERVICES.map((service) => [
            `Guest prefill, ${service.id}`,
            {
              row: (page) => serviceRow(page, service),
              start: [OFF, hours(2), NO_LIMIT],
              saved: [ON, hours(3), ...(service.supportsMaxThreads ? [threads(4)] : [])]
            }
          ])
        )
      },
      wrong
    );
    await followRead(
      browser,
      {
        ...pane,
        paths: [GUEST_DEFAULTS],
        settings: {
          'Time formats': row(
            'user.panes.prefs.timeFormats',
            ALL_FORMATS,
            t('user.guest.timeFormats.server24h.label')
          ),
          'Sharp corners': row(SHARP_CORNERS, OFF, ON),
          Tooltips: row('activeSessions.preferencesModal.tooltips', ON, OFF),
          'Datasource labels': row('user.guest.preferences.datasourceLabels.label', ON, OFF),
          'Client nicknames': row('user.guest.preferences.clientNicknames.label', OFF, ON)
        }
      },
      wrong
    );
    assertNone(wrong);
  }
);

/** How a person changes each field of a service's guest prefill row, and the value that is sent. */
const CHANGES = {
  enabledByDefault: {
    control: (row) => row.locator('button.rounded-full'),
    change: (page, control) => control.click()
  },
  durationHours: {
    control: (row, service) =>
      row.getByLabel(t('user.panes.prefs.accessLastsFor', { service: service.displayName })),
    change: (page, control) => pickOption(page, control, hours(1)),
    value: 1
  },
  maxThreadCount: {
    control: (row, service) =>
      row.getByLabel(t('user.panes.prefs.threadsFor', { service: service.displayName })),
    change: (page, control) => pickOption(page, control, threads(8)),
    value: 8
  }
};
const ORDERS = [
  ['change', 'save', 'answered'],
  ['change', 'answered', 'save'],
  ['answered', 'change', 'save'],
  ['change', 'failed', 'save']
];

browserTest(
  'a guest prefill setting changed before or after the read is saved with the other stored values',
  async (browser) => {
    const wrong = [];
    const stub = { ...answers(), ...savedPrefill };
    for (const [field, { control, change, value }] of Object.entries(CHANGES)) {
      const services = PREFILL_SERVICES.filter(
        (service) => field !== 'maxThreadCount' || service.supportsMaxThreads
      );
      assert.ok(services.length > 0, `no service has the field ${field}`);
      for (const order of ORDERS) {
        const sent = {};
        const serve = server(stub);
        const { route, end } = heldReads(stub, PREFILL_READS, (request) => {
          const { pathname } = new URL(request.request().url());
          if (request.request().method() !== 'POST' || !PREFILL_READS.includes(pathname))
            return serve(request);
          sent[pathname] = request.request().postDataJSON();
          return request.fulfill({ json: sent[pathname] });
        });
        const { context, page } = await openGuestAccess(browser, route);
        const save = detail(page).locator('.save-bar').getByRole('button');
        const steps = {
          change: async () => {
            for (const service of services) {
              const part = control(serviceRow(page, service), service);
              if (await canPress(part)) await change(page, part);
            }
          },
          save: async () => {
            if (!(await canPress(save))) return;
            await save.click();
            await waitFor(async () => !(await canPress(save)), 'the save never ended');
          },
          answered: async () => {
            await end('answered');
            await waitFor(async () => {
              const shown = await Promise.all(
                PREFILL_SERVICES.map((service) =>
                  serviceRow(page, service).evaluateAll(shownValues)
                )
              );
              return shown.every((values) => values.length > 0);
            }, 'the rows were never drawn after the read');
          },
          failed: async () => {
            await end('failed');
            await errorBox(page).first().waitFor();
          }
        };
        try {
          for (const step of order) {
            await steps[step]();
            await page.evaluate(settle);
          }
          if (order[0] === 'answered')
            assert.equal(
              Object.keys(sent).length,
              services.length,
              `${field}, ${order.join(', ')}: not every changed service was saved`
            );
          for (const service of services) {
            const body = sent[service.guestConfigPath];
            if (body === undefined) continue;
            const expected = { ...PREFILL_ROW, [field]: value ?? body[field] };
            for (const [name, stored] of Object.entries(expected))
              if (body[name] !== stored)
                wrong.push(
                  `${service.id}, ${field} (${order.join(', ')}): sent ${name} ${body[name]}, ` +
                    `not ${stored}`
                );
          }
        } finally {
          await context.close();
        }
      }
    }
    assertNone(wrong);
  }
);

browserTest(
  "a guest's pane names no thread limit and no time formats before it has read the guest defaults or after the read failed",
  async (browser) => {
    const wrong = [];
    const pane = {
      stub: { ...withGuest(), ...savedPrefill, [GUEST_DEFAULTS]: savedGuestDefaults },
      open: (browser, route) =>
        openPaneOf(browser, route, t('activeSessions.filters.guest'), SHARP_CORNERS)
    };
    const threaded = PREFILL_SERVICES.filter((service) => service.supportsMaxThreads);
    assert.ok(threaded.length > 0, 'no service with a thread limit was found');
    await followRead(
      browser,
      {
        ...pane,
        paths: PREFILL_READS,
        told: (page) => errorBox(page).first().waitFor(),
        settings: Object.fromEntries(
          threaded.map((service) => [
            `Threads, ${service.id}`,
            {
              row: (page) => serviceRow(page, service),
              start: [NO_LIMIT],
              saved: [threads(4)]
            }
          ])
        )
      },
      wrong
    );
    await followRead(
      browser,
      {
        ...pane,
        paths: [GUEST_DEFAULTS],
        told: async (page, problems) => {
          // The failed answers have arrived; an error box is drawn with them or not at all.
          await page.evaluate(settle);
          if ((await errorBox(page).count()) === 0)
            problems.push('Time formats: the pane shows no error after the read failed');
        },
        settings: {
          'Time formats': {
            row: (page) => settingRow(page, t, 'user.panes.prefs.timeFormats'),
            start: [ALL_FORMATS],
            saved: [t('user.guest.timeFormats.server24h.label')]
          }
        }
      },
      wrong
    );
    assertNone(wrong);
  }
);

browserTest(
  "an account's pane names no refresh rate after the read of the install-wide rate failed",
  async (browser) => {
    const RATE = '/api/system/refresh-rate';
    const stub = { ...withGuest(), [RATE]: { refreshRate: 'RELAXED' } };
    const account = { username: 'harbor-user', accountId: 'account-harbor' };
    stub['/api/sessions'].sessions = stub['/api/sessions'].sessions.map((session) =>
      session.id === GUEST_SESSION ? { ...session, ...account, sessionType: 'user' } : session
    );
    const [admin] = stub['/api/accounts'];
    assert.equal(admin.username, adminName);
    stub['/api/accounts'].push({
      ...admin,
      id: account.accountId,
      username: account.username,
      role: 'user',
      isMainAdmin: false
    });
    // The app draws nothing until this read ended, so only its two endings can be seen.
    const rateShown = async (route) => {
      const { context, page } = await openPaneOf(browser, route, account.username, SHARP_CORNERS);
      try {
        return await settingRow(page, t, 'user.panes.prefs.refreshRate').evaluateAll(shownValues);
      } finally {
        await context.close();
      }
    };
    assert.deepEqual(await rateShown(server(stub)), [t('user.guest.refreshRates.RELAXED')]);
    const shown = await rateShown(answerGet(RATE, failed, stub));
    assert.ok(
      !shown.includes(t('user.guest.refreshRates.STANDARD')),
      `the refresh rate shows "${shown.join(', ')}" after its read failed`
    );
  }
);

browserTest(
  'Schedules names no default notification style before it has read it or after the read failed',
  async (browser) => {
    const wrong = [];
    const STYLE = '/api/system/schedules/notification-display-mode';
    const style = (name) => t(`management.schedules.notificationStyle.${name}`);
    const inRow = (name) => t('management.schedules.notificationStyleDefault', { style: name });
    const stub = { ...schedulesAnswers('dark-default'), [STYLE]: { mode: 'condensed' } };
    stub['/api/system/schedules'] = stub['/api/system/schedules'].map((schedule) => ({
      ...schedule,
      notificationDisplayMode: 'condensed'
    }));
    await followRead(
      browser,
      {
        stub,
        paths: [STYLE],
        open: async (browser, route) => {
          const opened = await openTab(browser, {
            width: WIDTH,
            language: 'en',
            stored: { 'management-active-section': 'schedules' },
            tab: 'management',
            shown: '.schedule-item',
            route
          });
          await opened.page
            .getByRole('button', { name: t('management.schedules.showDetails'), exact: true })
            .first()
            .click();
          return opened;
        },
        // The page draws no error for this read, so the request's end is all there is to wait for.
        told: (page) => page.evaluate(settle),
        settings: {
          'Default notification style': {
            row: (page) => page.locator('.schedule-default-style-control'),
            start: [style('full')],
            saved: [style('condensed')]
          },
          "A schedule's notification style": {
            row: (page) =>
              page
                .locator('.schedule-detail-row', {
                  has: page.getByText(t('management.schedules.notificationStyleLabel'), {
                    exact: true
                  })
                })
                .first(),
            start: [inRow(style('full'))],
            saved: [inRow(style('condensed'))]
          }
        }
      },
      wrong
    );
    assertNone(wrong);
  }
);

const OWN_PREFERENCES = '/api/user-preferences';
/** `answers()` whose signed-in admin stored the opposite of every switch and a 12-hour clock. */
const ownStub = () => {
  const stub = answers();
  stub[OWN_PREFERENCES] = {
    ...stub[OWN_PREFERENCES],
    sharpCorners: true,
    disableTooltips: true,
    disableStickyNotifications: true,
    picsAlwaysVisible: true,
    showDatasourceLabels: false,
    use24HourFormat: false
  };
  return stub;
};

browserTest(
  'Display Preferences draws no switch at its start value before the read or after it failed',
  async (browser) => {
    const wrong = [];
    const DISPLAY = 'management.sections.displayPreferences';
    /** Whether each switch is on once the saved row is read. */
    const SWITCHES = {
      [`${DISPLAY}.sharpCorners`]: true,
      'activeSessions.preferencesModal.tooltips': false,
      'activeSessions.preferencesModal.stickyNotifications.title': false,
      [`${DISPLAY}.keepNotificationsVisible`]: true,
      [`${DISPLAY}.showDatasourceLabels`]: false
    };
    for (const ending of ['answered', 'failed']) {
      const { route, end } = heldReads(ownStub(), [OWN_PREFERENCES]);
      const { context, page } = await openTab(browser, {
        width: WIDTH,
        language: 'en',
        stored: { 'management-active-section': 'settings' },
        tab: 'management',
        shown: '.management-nav-container',
        route
      });
      try {
        await expandAll(page);
        const box = (key) => page.getByRole('checkbox', { name: t(key), exact: true });
        const check = async (when) => {
          await page.evaluate(settle);
          for (const [key, saved] of Object.entries(SWITCHES)) {
            if (!(await box(key).isVisible())) continue;
            const on = await box(key).isChecked();
            if (on !== saved) wrong.push(`${t(key)} is drawn ${on ? 'on' : 'off'} ${when}`);
          }
        };
        await check('while the preferences are read');
        await end(ending);
        if (ending === 'failed') {
          await page
            .locator('.alert', { hasText: t('activeSessions.errors.loadPreferences') })
            .first()
            .waitFor();
          await check('after the read failed');
        } else {
          for (const [key, saved] of Object.entries(SWITCHES))
            await waitFor(
              async () => (await box(key).isVisible()) && (await box(key).isChecked()) === saved,
              `${t(key)} never showed the saved value`
            );
        }
      } finally {
        await context.close();
      }
    }
    assertNone(wrong);
  }
);

browserTest(
  'the clock in the page header names no time setting before it has read it or after the read failed',
  async (browser) => {
    const wrong = [];
    const setting = (name) => t(`common.timezoneSelector.options.${name}.label`);
    // A phone's header has room for the clock's icon only, so there its menu alone names the setting.
    for (const width of [WIDTH, 390]) {
      for (const ending of ['answered', 'failed']) {
        const { route, end } = heldReads(ownStub(), [OWN_PREFERENCES]);
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          tab: 'dashboard',
          shown: 'main',
          route
        });
        try {
          const clock = page
            .getByRole('combobox', { name: t('common.timezoneSelector.title'), exact: true })
            .locator('visible=true');
          /** The time the header shows, and the setting its menu marks as picked. */
          const read = async () => {
            await page.evaluate(settle);
            if ((await clock.count()) === 0) return { time: '', picked: [] };
            const time = (await clock.innerText()).trim();
            if (!(await clock.isEnabled())) return { time, picked: [] };
            await clock.click();
            await page.evaluate(settle);
            const picked = await page
              .locator('.ed-dropdown [role="option"][aria-selected="true"]')
              .allInnerTexts();
            await page.keyboard.press('Escape');
            return { time, picked };
          };
          const check = async (when) => {
            const { time, picked } = await read();
            if (/^\d+:\d+$/.test(time)) wrong.push(`${width} px: a 24-hour time ${when}`);
            for (const option of picked)
              if (option.includes(setting('server24')))
                wrong.push(`${width} px: "${setting('server24')}" is picked ${when}`);
          };
          await check('while the setting is read');
          await end(ending);
          if (ending === 'failed') {
            await check('after the read failed');
            continue;
          }
          await waitFor(async () => {
            const { time, picked } = await read();
            return (
              (width === 390 || /^\d+:\d+ [AP]M$/.test(time)) &&
              picked.some((option) => option.includes(setting('server12')))
            );
          }, `${width} px: the clock never showed the saved setting`);
        } finally {
          await context.close();
        }
      }
    }
    assertNone(wrong);
  }
);
