import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, mountSessionPreferences } from './component-hooks.mjs';
import { elementsIn, inert, withStubs } from './component-tree.mjs';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { heldRoute } from './loading-pieces-harness.mjs';
import { ACCOUNT, mountWindow } from './refresh-rate-window.mjs';
import {
  answers,
  expandAll,
  failed,
  onPhones,
  openTab,
  openUsers,
  pickRow,
  rectsOverlap,
  settingRow,
  waitFor,
  withGuest
} from './tab-page.mjs';
import {
  browserTest,
  compileToUrl,
  make,
  server,
  settle,
  translator
} from './transpile-module.mjs';
import { prefillServiceConfigUrl } from './user-sessions-hook.mjs';

/**
 * A setting that is not read yet stands under a loading bar. The bar is as large as the control that
 * replaces it and stands in the same place, so no row moves when the answer lands, and a failed read
 * keeps the height too. A push that beats the read opens the fields. The browser tests need a build
 * and `PLAYWRIGHT_PATH`.
 */

const { PREFILL_SERVICES } = await import(prefillServiceConfigUrl);
const { getNotificationStyleOptions } = await import(
  await compileToUrl('../src/components/features/management/schedules/constants.ts')
);
const t = translator('en');

const CLOCK = 'src/components/common/TimezoneSelector.tsx';
const WIDTHS = [1440, 768, 390, 320];
const GUEST_DEFAULTS = '/api/system/default-guest-preferences';
const OWN_PREFERENCES = '/api/user-preferences';
const RATE = '/api/system/refresh-rate';
const STYLE = '/api/system/schedules/notification-display-mode';
const PREFILL_READS = PREFILL_SERVICES.map((service) => service.guestConfigPath);
const PREFILL_ROW = { enabledByDefault: false, durationHours: 2, maxThreadCount: null };
const savedPrefill = Object.fromEntries(PREFILL_READS.map((path) => [path, PREFILL_ROW]));
const SHARP_CORNERS = 'user.guest.preferences.sharpCorners.label';

/** The server of `stub`; the reads of `paths` wait until `answer` or `fail` ends them. */
const holdReads = (stub, paths) => {
  const hold = (url, request) => request.method() === 'GET' && paths.includes(url.pathname);
  const serve = server(stub);
  const held = heldRoute(serve, { hold });
  return {
    route: held.route,
    answer: () => held.release(serve),
    fail: () =>
      held.release((route) => {
        const request = route.request();
        return hold(new URL(request.url()), request) ? failed(route) : serve(route);
      })
  };
};

/**
 * Runs in the page: the height of the first drawn `scope`, and in the order of the page the box of
 * every control in it, measured from its corner. A control under a visible loading bar gives the
 * bar's box; the bars of rows that only hold the room of a failure are not visible.
 */
const measure = ({ scope, controls }) => {
  const root = [...globalThis.document.querySelectorAll(scope)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  const corner = root.getBoundingClientRect();
  const drawn = [...root.querySelectorAll(controls)].filter(
    (element) =>
      element.getBoundingClientRect().width > 0 && !element.parentElement.closest(controls)
  );
  return {
    height: corner.height,
    boxes: drawn.map((element) => {
      const bar = element.closest('.invisible')?.nextElementSibling;
      const held =
        bar?.matches('.skeleton-shimmer') && bar.checkVisibility({ visibilityProperty: true });
      const shown = held ? bar : element;
      const box = shown.getBoundingClientRect();
      return {
        held: shown === bar,
        name: element.getAttribute('aria-label') ?? element.textContent.trim().slice(0, 30),
        x: box.left - corner.left,
        y: box.top - corner.top,
        width: box.width,
        height: box.height
      };
    })
  };
};
const CONTROLS =
  'button.ed-trigger, .msd-trigger, button.rounded-full, input[type="checkbox"], [role="checkbox"]';

const openManagement = async (browser, options, section, shown) =>
  openTab(browser, {
    ...options,
    stored: { 'management-active-section': section },
    tab: 'management',
    shown
  });

/** Where each group of settings stands, how to open it, and the reads that fill it. */
const GROUPS = [
  {
    name: 'Guest access',
    scope: '.split-view-detail',
    paths: [...PREFILL_READS, GUEST_DEFAULTS],
    stub: () => ({ ...answers(), ...savedPrefill }),
    open: async (browser, options, translate) => {
      const opened = await openUsers(browser, options);
      await pickRow(opened.page, translate, translate('activeSessions.access.title'));
      await settingRow(opened.page, translate, SHARP_CORNERS).locator('visible=true').waitFor();
      return opened;
    },
    keepsHeightAfterFailure: true
  },
  {
    name: "a guest's pane",
    scope: '.split-view-detail',
    paths: [...PREFILL_READS, GUEST_DEFAULTS],
    // Values of the guest's own, so "Use default" stands beside them once the default is known.
    stub: () => ({
      ...withGuest({ allowedTimeFormats: ['utc'], refreshRate: 'SLOW' }),
      ...savedPrefill
    }),
    open: async (browser, options, translate) => {
      const opened = await openUsers(browser, options);
      await pickRow(opened.page, translate, translate('activeSessions.filters.guest'));
      await settingRow(opened.page, translate, SHARP_CORNERS).locator('visible=true').waitFor();
      return opened;
    }
  },
  {
    name: 'Display Preferences',
    scope: '.group.themed-border-radius:has(input[type="checkbox"])',
    paths: [OWN_PREFERENCES],
    stub: answers,
    open: async (browser, options, translate) => {
      const opened = await openManagement(
        browser,
        options,
        'settings',
        '.management-nav-container'
      );
      await expandAll(opened.page, translate);
      return opened;
    },
    keepsHeightAfterFailure: true
  },
  {
    name: 'Schedules',
    scope: '.schedule-default-style-control',
    paths: [STYLE],
    stub: () => ({ ...schedulesAnswers('dark-default'), [STYLE]: { mode: 'full' } }),
    open: (browser, options) => openManagement(browser, options, 'schedules', '.schedule-item'),
    keepsHeightAfterFailure: true
  },
  {
    name: 'the page header',
    scope: 'header',
    paths: [OWN_PREFERENCES],
    stub: answers,
    open: (browser, options) => openTab(browser, { ...options, tab: 'dashboard', shown: 'main' }),
    keepsHeightAfterFailure: true
  }
];

for (const group of GROUPS) {
  browserTest(
    `${group.name}: each loading bar has the place and the size of its control, and nothing moves when the read ends`,
    async (browser) => {
      let bars = 0;
      const reads = {};
      await onPhones(browser, {
        widths: WIDTHS,
        target: { fixedClock: true },
        open: async (chromium, options) => {
          Object.assign(reads, holdReads(group.stub(), group.paths));
          return group.open(
            chromium,
            { ...options, route: reads.route },
            translator(options.language)
          );
        },
        read: async (page) => {
          const target = { scope: group.scope, controls: CONTROLS };
          await page.evaluate(settle);
          const held = await page.evaluate(measure, target);
          await reads.answer();
          await waitFor(
            async () => (await page.evaluate(measure, target)).boxes.every((box) => !box.held),
            `${group.name}: a bar stays after the answer`
          );
          await page.evaluate(settle);
          const loaded = await page.evaluate(measure, target);
          const problems = [];
          const off = (a, b) => Math.abs(a - b) > 1;
          if (off(held.height, loaded.height))
            problems.push(`${group.name} goes from ${held.height} to ${loaded.height} px`);
          if (held.boxes.length !== loaded.boxes.length)
            problems.push(`${held.boxes.length} controls became ${loaded.boxes.length}`);
          held.boxes.forEach((before, index) => {
            const after = loaded.boxes[index];
            if (before.held) bars += 1;
            const moved = ['x', 'y', 'width', 'height'].filter(
              (side) => after && off(before[side], after[side])
            );
            for (const side of moved)
              problems.push(
                `${before.held ? 'bar of ' : ''}"${after.name}": ${side} ${before[side]}, then ${after[side]}`
              );
          });
          return problems;
        }
      });
      assert.ok(bars > 0, `${group.name}: no loading bar was drawn while the read was out`);
    }
  );

  if (group.keepsHeightAfterFailure)
    browserTest(`${group.name}: a failed read keeps the height`, async (browser) => {
      const reads = {};
      await onPhones(browser, {
        widths: WIDTHS,
        target: { fixedClock: true },
        open: async (chromium, options) => {
          Object.assign(reads, holdReads(group.stub(), group.paths));
          return group.open(
            chromium,
            { ...options, route: reads.route },
            translator(options.language)
          );
        },
        read: async (page) => {
          const target = { scope: group.scope, controls: CONTROLS };
          await page.evaluate(settle);
          const held = await page.evaluate(measure, target);
          await reads.fail();
          await waitFor(
            async () => (await page.evaluate(measure, target)).boxes.every((box) => !box.held),
            `${group.name}: a bar stays after the read failed`
          );
          await page.evaluate(settle);
          const { height } = await page.evaluate(measure, target);
          return Math.abs(height - held.height) > 1
            ? [`${group.name} goes from ${held.height} to ${height} px`]
            : [];
        }
      });
    });
}

/** Runs in the page: the header row that is drawn, its controls' boxes and whether it is too wide. */
const readHeader = () => {
  const row = [
    ...globalThis.document.querySelectorAll('.header-controls, .header-mobile-controls')
  ].find((element) => element.getBoundingClientRect().height > 0);
  const boxes = [...row.querySelectorAll('button, .ed-trigger')]
    .filter((element) => element.getBoundingClientRect().width > 0)
    .filter((element) => !element.parentElement.closest('button, .ed-trigger'))
    .map((element) => {
      const { left, top, right, bottom } = element.getBoundingClientRect();
      return { name: element.innerText.trim(), left, top, right, bottom };
    });
  return {
    boxes,
    innerWidth: globalThis.innerWidth,
    pageWidth: globalThis.document.documentElement.scrollWidth
  };
};

browserTest(
  'the header has room for two failed settings, and the lost connection takes neither place',
  async (browser) => {
    const reads = {};
    let hub;
    await onPhones(browser, {
      widths: [1440, 1024, 768, 390, 320],
      open: async (chromium, options) => {
        Object.assign(reads, holdReads(answers(), [OWN_PREFERENCES, RATE]));
        await reads.fail();
        const opened = await openTab(chromium, {
          ...options,
          route: reads.route,
          tab: 'dashboard',
          shown: 'main'
        });
        ({ hub } = opened);
        return opened;
      },
      read: async (page, translate) => {
        const problems = [];
        const retry = page.locator('header').getByRole('button', {
          name: translate('common.failedToLoad'),
          exact: true
        });
        await waitFor(
          async () => (await retry.locator('visible=true').count()) === 2,
          'the header does not show both failures'
        );
        const before = await page.evaluate(readHeader);
        if (before.pageWidth > before.innerWidth)
          problems.push(`the page is ${before.pageWidth} px wide`);
        for (const [index, box] of before.boxes.entries()) {
          if (box.left < 0 || box.right > before.innerWidth) problems.push(`"${box.name}" is cut`);
          if (Math.abs(box.top - before.boxes[0].top) > 4)
            problems.push(`"${box.name}" stands on another line`);
          for (const other of before.boxes.slice(index + 1))
            if (rectsOverlap(box, other)) problems.push(`"${box.name}" lies on "${other.name}"`);
        }

        hub.drop();
        await waitFor(
          async () => (await retry.locator('visible=true').count()) === 0,
          'the failures stay visible while the connection is lost'
        );
        const after = await page.evaluate(readHeader);
        assert.deepEqual(
          after.boxes.map(({ left, right }) => [left, right]),
          before.boxes.map(({ left, right }) => [left, right]),
          'the header moved when the connection was lost'
        );
        const reached = await page.evaluate((name) => {
          const buttons = [...globalThis.document.querySelectorAll('header button')].filter(
            (button) =>
              button.innerText.trim() === name ||
              button.getAttribute('aria-label') === name ||
              button.matches('.invisible')
          );
          return buttons.map((button) => {
            button.focus();
            return globalThis.document.activeElement === button;
          });
        }, translate('common.failedToLoad'));
        if (reached.length === 0) problems.push('no failed button is left in the header');
        if (reached.includes(true)) problems.push('an invisible button takes the keyboard focus');
        return problems;
      }
    });
  }
);

browserTest('a push that beats the read opens the fields it filled', async (browser) => {
  const [service] = PREFILL_SERVICES;
  const reads = holdReads(answers(), [...PREFILL_READS, OWN_PREFERENCES]);
  const { context, page, hub } = await openUsers(browser, {
    width: 1440,
    language: 'en',
    route: reads.route
  });
  try {
    await pickRow(page, t, t('activeSessions.access.title'));
    const field = (each) =>
      page.getByRole('combobox', {
        name: t('user.panes.prefs.accessLastsFor', { service: each.displayName })
      });
    const clock = page
      .getByRole('combobox', { name: t('common.timezoneSelector.title'), exact: true })
      .locator('visible=true');
    const warning = page.getByText(
      t('user.panes.prefs.everyGuestCan', { service: service.displayName }),
      { exact: true }
    );
    assert.equal(await field(service).count(), 0, 'the field is open before its row is known');
    assert.equal(await warning.count(), 0, 'the warning names a service whose row is not known');
    assert.equal(await clock.count(), 0, 'the clock is open before the preferences are known');

    hub.send(service.guestConfigChangedEvent, {
      enabledByDefault: true,
      durationHours: 3,
      [service.configEventThreadField]: null
    });
    await field(service).waitFor();
    await warning.waitFor();
    assert.match(
      await field(service).innerText(),
      new RegExp(t('user.guest.prefillDurationOptions.3')),
      'the field does not show the pushed length'
    );
    for (const other of PREFILL_SERVICES.slice(1))
      assert.equal(await field(other).count(), 0, `${other.id} opened without a row`);

    const [own] = answers()['/api/sessions'].sessions;
    hub.send('UserPreferencesUpdated', {
      sessionId: own.id,
      preferences: { ...answers()[OWN_PREFERENCES], use24HourFormat: false }
    });
    await clock.waitFor();
    assert.match(await clock.innerText(), /[AP]M/, 'the clock does not show the pushed setting');
  } finally {
    await context.close();
  }
});

const ROW = {
  selectedTheme: null,
  sharpCorners: true,
  useLocalTimezone: false,
  useUtcTimezone: true,
  use24HourFormat: false
};
const answerWith = (row) => ({ ok: true, status: 200, json: async () => row });
/** Draws the page until its pending promises and effects have run. */
const settlePage = async (page) => {
  for (let step = 0; step < 6; step += 1) {
    page.shown();
    await new Promise((resolve) => setImmediate(resolve));
  }
  return page.shown();
};

test('another session signed in without a sign-out is read at once, and is unread until then', async (t) => {
  const page = await mountSessionPreferences('session-1');
  t.after(page.unmount);
  assert.equal((await settlePage(page)).unread, true);
  assert.equal(page.reads.length, 1);
  page.reads[0].resolve(answerWith(ROW));
  assert.equal((await settlePage(page)).unread, false);

  // The live connection stays as it is, so no reconnect asks for the row.
  page.viewer.sessionId = 'session-2';
  assert.equal((await settlePage(page)).unread, true, "the first session's answer counts for both");
  assert.equal(page.reads.length, 2, 'nobody reads the row of the session that took over');
  page.reads[1].resolve(answerWith({ ...ROW, sharpCorners: false }));
  const shown = await settlePage(page);
  assert.equal(shown.unread, false);
  assert.equal(shown.currentPreferences.sharpCorners, false);
});

test('a pick that is not saved yet does not count as the read of the preferences', async (t) => {
  const page = await mountSessionPreferences('session-1');
  t.after(page.unmount);
  (await settlePage(page)).setOptimisticPreference('selectedTheme', 'ocean');
  assert.equal((await settlePage(page)).unread, true);
});

test('a refused pick asks again for the install-wide rate whose read it overtook', async (t) => {
  const shipped = { fetch: globalThis.fetch, window: globalThis.window };
  t.after(() => Object.assign(globalThis, shipped));
  const client = await mountWindow({
    auth: ACCOUNT,
    own: { row: { refreshRate: null, refreshRateLocked: false } },
    server: { systemRate: 'RELAXED', guestDefault: 'ULTRA' }
  });
  const answered = globalThis.fetch;
  const reads = [];
  globalThis.fetch = (url, options) =>
    url === RATE && (options?.method ?? 'GET') === 'GET'
      ? new Promise((resolve) => reads.push(resolve))
      : answered(url, options);
  const answerRate = (resolve) => resolve(Response.json({ refreshRate: 'RELAXED' }));

  const first = await client.settle();
  assert.equal(reads.length, 1);
  assert.equal(first?.systemRate ?? null, null, 'the rate has a value before its read');
  void client.value().setRefreshRate('SLOW');
  await client.settle();
  const [save] = client.saves.splice(0);
  answerRate(reads[0]);
  await client.settle();
  await client.answer(save, 500);
  for (const read of reads.slice(1)) answerRate(read);
  await client.settle();
  assert.equal(
    client.value().systemRate,
    'RELAXED',
    'the install-wide rate stays unknown for good'
  );
});

test('"Use default" keeps the rate of a window that could not read the install-wide rate', async (t) => {
  const shipped = { fetch: globalThis.fetch, window: globalThis.window };
  t.after(() => Object.assign(globalThis, shipped));
  const client = await mountWindow({
    auth: ACCOUNT,
    own: { row: { refreshRate: 'SLOW', refreshRateLocked: false } },
    server: { systemRate: 'RELAXED', guestDefault: 'ULTRA' }
  });
  const answered = globalThis.fetch;
  globalThis.fetch = (url, options) =>
    url === RATE ? Promise.resolve(new Response('{}', { status: 500 })) : answered(url, options);
  assert.equal((await client.shown()).shown, 'SLOW');
  client.hub.deliver('GuestRefreshRateUpdated', { sessionId: ACCOUNT.sessionId, refreshRate: '' });
  assert.equal((await client.shown()).shown, 'SLOW', 'the window moved to a rate nobody stored');
});

test("a guest's clock menu marks no default before the guest defaults are read or after that failed", async (t) => {
  const { hooks, draw, unmount } = hookStore();
  t.after(unmount);
  const Dropdown = inert('EnhancedDropdown');
  const guestDefaults = { prefs: { allowedTimeFormats: [] }, loading: true, error: null };
  const Clock = make(
    CLOCK,
    'TimezoneSelector',
    withStubs(CLOCK, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useTimezone: () => ({ use24HourFormat: true }),
      useAuth: () => ({ authMode: 'guest' }),
      useSessionPreferences: () => ({ currentPreferences: null, unread: false, error: null }),
      useDefaultGuestPreferences: () => guestDefaults,
      useErrorHandler: () => ({ notifyError: () => undefined }),
      timeSettingFromClock: () => 'server-24h',
      getEffectiveTimezone: () => 'UTC',
      getTimeInTimezone: () => ({ hour: 9, minute: 5 }),
      getTimeFormatOptions: () => ['server-24h', 'utc'].map((value) => ({ value, label: value })),
      EnhancedDropdown: Dropdown
    })
  );
  const marked = () => {
    draw(() => Clock({}));
    const [menu] = elementsIn(draw(() => Clock({}))).filter((each) => each.type === Dropdown);
    return menu.props.options.map(({ label }) => label).filter((label) => label.includes('('));
  };
  assert.deepEqual(marked(), [], 'a default is marked while it is read');
  Object.assign(guestDefaults, { loading: false, error: 'HTTP 500' });
  assert.deepEqual(marked(), [], 'a default is marked after its read failed');
  guestDefaults.error = null;
  assert.deepEqual(marked(), ['server-24h (common.timezoneSelector.defaultLabel)']);
});

test('an unknown default style is offered as "Default" without the name of a style', () => {
  const [unknown] = getNotificationStyleOptions(t, null);
  assert.equal(unknown.value, 'default');
  assert.equal(unknown.label, 'Default');
  assert.equal(getNotificationStyleOptions(t, 'full')[0].label, 'Default (Full card)');
});
