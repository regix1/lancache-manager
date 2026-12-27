import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { FREE, openIntegrations, PLATFORMS } from './integration-sign-in-page.mjs';
import { SLACK_PX } from './live-refetch-harness.mjs';
import { prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import {
  answers,
  detail,
  managementCard,
  openTab,
  openUsers,
  pickRow,
  POPUP,
  waitFor
} from './tab-page.mjs';
import { browserTest, operationRunRow, server, settle, translator } from './transpile-module.mjs';

/**
 * Settings that are read again while a person works on the page, in the built app. When that read
 * fails, an error box stands where the controls were. The place keeps its height, an open dropdown
 * closes, and no control that is not shown can be pressed or reached with the keyboard. What was
 * typed in an open sign-in dialog stays. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const WIDTHS = [1440, 390];
const FAILED = { status: 500, json: {} };

const heightOf = async (part) => (await part.boundingBox()).height;

/** In the page: the controls inside `part` that take the keyboard's focus, but for Retry and the heading's help. */
const reachable = (part, retry) =>
  part.evaluate(
    (element, word) =>
      [...element.querySelectorAll('button, input, select, textarea, a[href], [tabindex]')]
        .filter(
          (control) =>
            control.textContent.trim() !== word && !control.closest('.pane-section__title')
        )
        .filter((control) => {
          control.focus();
          return control.ownerDocument.activeElement === control;
        })
        .map((control) => control.getAttribute('aria-label') ?? control.textContent.trim()),
    retry
  );

/** `serve` whose GETs of `paths` wait for `state.first`, when there is one, and fail once `state.failing` is set. */
const failingRoute = (state, paths, serve) => async (route) => {
  const request = route.request();
  if (request.method() !== 'GET' || !paths.includes(new URL(request.url()).pathname))
    return serve(route);
  await state.first?.promise;
  return state.failing ? route.fulfill(FAILED) : serve(route);
};

/**
 * The settings with a dropdown, by the place each stands for. `part` is what keeps its height. With
 * `onFirstRead` the box shows only when the first read fails, while the dropdowns are there already.
 */
const SETTINGS = {
  'PrefillPanel, the run settings': {
    paths: ['/api/system/prefill-defaults'],
    title: 'prefill.errors.failedLoadSettings',
    open: (browser, width, route) =>
      openTab(browser, {
        width,
        language: 'en',
        stored: { 'lancache-selected-service': 'steam' },
        tab: 'prefill',
        shown: '.prefill-log-card',
        route: steamHubRoute(route(server({ ...prefillAnswers(), '/api/prefill-admin/cache': [] })))
      }),
    part: (page) =>
      page
        .locator('.themed-card', { has: page.locator('h2', { hasText: t('nav.prefill') }) })
        .last(),
    readAgain: ({ hub }) => hub.send('PrefillDefaultsChanged', {})
  },
  'GuestConfiguration, guest prefill': {
    paths: ['prefill', 'epic-prefill', 'battlenet-prefill', 'riot-prefill', 'xbox-prefill'].map(
      (service) => `/api/auth/guest/${service}/config`
    ),
    title: 'user.guest.prefill.errors.loadConfig',
    section: 'user.panes.sections.guestPrefill',
    onFirstRead: true,
    barsBeforeRead: true
  },
  'GuestConfiguration, what a guest sees': {
    paths: ['/api/system/default-guest-preferences'],
    title: 'user.guest.errors.loadPreferences',
    section: 'user.panes.sections.guestSees',
    onFirstRead: true
  }
};

/** Opens Users > Guest access, with every prefill service switched on for guests. */
const openGuestAccess = async (browser, width, route, { paths }) => {
  const stub = answers();
  for (const path of paths)
    if (path.endsWith('prefill/config')) stub[path] = { enabledByDefault: true, durationHours: 2 };
  const opened = await openUsers(browser, { width, language: 'en', route: route(server(stub)) });
  await opened.hub.handshakesReach(1);
  await pickRow(opened.page, t, t('activeSessions.access.title'));
  return opened;
};

for (const [name, settings] of Object.entries(SETTINGS))
  browserTest(`${name}: a failed read keeps the room and closes the dropdown`, async (browser) => {
    const wrong = [];
    for (const width of WIDTHS) {
      const first = settings.onFirstRead ? Promise.withResolvers() : undefined;
      const state = { failing: false, first };
      const route = (serve) => failingRoute(state, settings.paths, serve);
      const opened = await (settings.open ?? openGuestAccess)(browser, width, route, settings);
      const { context, page, hub } = opened;
      try {
        const part =
          settings.part?.(page) ??
          detail(page).locator('.user-settings-group', {
            has: page.locator('.pane-section__title', { hasText: t(settings.section) })
          });
        if (settings.barsBeforeRead) {
          await part.locator('.skeleton-shimmer').first().waitFor();
          await page.evaluate(settle);
        } else {
          await part.locator('.ed-trigger').first().waitFor();
          await page.evaluate(settle);
        }
        const before = await heightOf(part);
        if (!settings.barsBeforeRead) {
          await part.locator('.ed-trigger').first().click();
          await page.locator(POPUP).first().waitFor();
        }
        state.failing = true;
        if (first) first.resolve();
        else if (settings.readAgain) settings.readAgain(opened);
        else {
          hub.drop();
          await hub.handshakesReach(2);
        }
        await part.locator('.alert', { hasText: t(settings.title) }).waitFor();
        await page.evaluate(settle);
        const after = await heightOf(part);
        if (Math.abs(after - before) > SLACK_PX)
          wrong.push(`${width} px: ${before} px with its controls, ${after} px failed`);
        const menus = await page.locator(POPUP).locator('visible=true').count();
        if (menus > 0) wrong.push(`${width} px: the dropdown is still open`);
        const left = await reachable(part, t('common.retry'));
        if (left.length > 0) wrong.push(`${width} px: can still be reached: ${left.join(', ')}`);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  });

browserTest(
  'the Steam card keeps its height, and its dialog the typed text, when the status read fails',
  async (browser) => {
    const wrong = [];
    for (const width of WIDTHS) {
      const state = { failing: false };
      const { context, page, dialog, hub } = await openIntegrations(browser, width, {
        [`GET ${PLATFORMS.Steam.status}`]: (route) =>
          route.fulfill(state.failing ? FAILED : { json: FREE })
      });
      try {
        const opener = page.locator('.steam-integration .mgmt-row__actions button').first();
        const card = managementCard(page, 'management.sections.integrations.steamCard.title');
        await waitFor(() => opener.isEnabled(), 'the sign-in never turned on');
        const before = await heightOf(card);
        await opener.click();
        const typed = { 'input[type="text"]': 'alice', 'input[type="password"]': 'secret' };
        for (const [field, text] of Object.entries(typed)) await dialog.locator(field).fill(text);
        state.failing = true;
        hub.send('SteamAuthStatusChanged', {});
        await card
          .locator('.alert', { hasText: t('management.sections.integrations.steamCard.loadError') })
          .waitFor();
        await page.evaluate(settle);
        const after = await heightOf(card);
        if (Math.abs(after - before) > SLACK_PX)
          wrong.push(`${width} px: ${before} px before, ${after} px failed`);
        for (const [field, text] of Object.entries(typed))
          if ((await dialog.locator(field).inputValue()) !== text)
            wrong.push(`${width} px: ${field} lost its text`);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  }
);

browserTest(
  'the corruption card adds no empty room under its failure while a scan runs',
  async (browser) => {
    const wrong = [];
    const run = operationRunRow('op-corruption-scan', {
      operationType: 'corruptionDetection',
      name: 'Corruption Scan',
      percentComplete: 40
    });
    const path = '/api/cache/corruption/cached';
    for (const width of WIDTHS) {
      const answer = Promise.withResolvers();
      const base = server(makeStub({ runs: [run] }));
      const { context, page } = await openTab(browser, {
        width,
        language: 'en',
        stored: {
          'management-active-section': 'storage',
          'management-corruption-expanded': 'true'
        },
        tab: 'management',
        shown: '.management-nav-container',
        route: async (route) => {
          if (new URL(route.request().url()).pathname !== path) return base(route);
          await answer.promise;
          return route.fulfill(FAILED);
        }
      });
      try {
        const card = managementCard(page, 'management.corruption.title');
        await card.locator('.animate-spin').first().waitFor();
        await page.evaluate(settle);
        const scanning = await heightOf(card);
        answer.resolve();
        const box = card.locator('.alert', {
          hasText: t('management.corruption.errors.loadCachedData')
        });
        await box.waitFor();
        await page.evaluate(settle);
        // The box and the one gap above it are all that is added to the scan's own lines.
        const GAP_PX = 12;
        const added = (await heightOf(card)) - scanning - (await heightOf(box)) - GAP_PX;
        if (added > SLACK_PX) wrong.push(`${width} px: ${added} px of empty room`);
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(wrong, [], wrong.join('\n'));
  }
);
