import assert from 'node:assert/strict';
import test from 'node:test';
import { openNewNickname, PICKED, pickAnswers } from './clients-new-nickname.mjs';
import { CARD, GEAR, openDemo } from './downloads-demo.mjs';
import { adminAnswers, dashboardBatch } from './live-refetch-harness.mjs';
import { closeMenu, openTab, resize, showing, showTab } from './tab-page.mjs';
import { builtAppOrigin, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The removable filter chips (the shared IpChip) in the built app (run `npm run build` first), at
// 1440 px. On the Dashboard Downloads card, filled by Demo Mode: with motion allowed, each change
// of the chip's remove control into hover, press and keyboard focus eases every look it changes
// through a transition, and a removed chip leaves through an exit (drawn for more than one frame
// with a look in between) while the chip beside it moves over more than one frame; with reduced
// motion, none of those changes runs a transition and the removed chip is gone at once. On the
// Downloads page: the cache-result chip of a group's session filters leaves through an exit too,
// and two address chips of a group's session filters removed less than 150 ms apart, in either order, both stay removed. In
// Management > Clients: a pre-filled address of a new nickname, whose x marks it for removal
// rather than taking it away, stays drawn and struck through, and its undo brings it back. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTH = 1440;
const REMOVE_SERVICE = t('dashboard.downloadsPanel.chips.removeService');
const REMOVE_CLIENT = t('dashboard.downloadsPanel.chips.removeClient');
const CHIP = '.ip-chip';
// A Downloads group's session filter choice "Cached" and the cache-result chip that choice draws.
const CACHED_CHOICE = t('downloads.tab.sessionFilters.cacheStatus.cached');
const REMOVE_CACHE_STATUS = t('downloads.tab.sessionFilters.chips.removeCacheStatus');
// One Downloads group of 12 sessions from two addresses, so its session filters show.
const SESSION_ADDRESSES = ['10.0.0.21', '10.0.0.22'];
const SESSION_IDS = Array.from({ length: 12 }, (_, index) => index + 1);
const SESSION_GROUP = 'game-appid-730';
const removeAddress = (address) =>
  t('downloads.tab.sessionFilters.chips.removeIp', { value: address });
// Less than the 150 ms the review names between two removals.
const SECOND_CLICK_MS = 60;
// A new nickname's pre-filled address chip: its x marks it, and the same control then undoes that.
const removeLabel = (address) => `${t('common.remove')} ${address}`;
const undoLabel = (address) => `${t('modals.clientGroup.actions.undoRemove')} ${address}`;
// The least opacity a chip marked for removal keeps, so it still reads as drawn.
const MARKED_OPACITY = 0.5;
// The looks a state change can ease; a discrete one, such as the outline style, cannot.
const EASED_LOOKS = [
  'background-color',
  'color',
  'opacity',
  'outline-color',
  'outline-width',
  'outline-offset',
  'box-shadow',
  'transform',
  'scale',
  'border-top-color',
  'filter'
];
// The states of the remove control, each forced from the one before it; press is a pressed hover.
const STATES = [
  { name: 'hover', from: [], to: ['hover'] },
  { name: 'press', from: ['hover'], to: ['hover', 'active'] },
  { name: 'focus', from: [], to: ['focus', 'focus-visible'] }
];
// Longer than any eased change the chips may take, so a look is read once it has settled.
const SETTLE_MS = 700;
// How long the removed chip is watched after the click, in the page's animation time.
const WATCH_MS = 400;
// One frame of a 60 Hz screen. A removal is read one such step of animation time at a time, with
// the page's own animation clock stopped, so how often a busy machine draws cannot change a reading.
const FRAME_MS = 1000 / 60;
// The longest a removed chip may stay drawn under reduced motion, in ms.
const INSTANT_MS = 100;
// The largest share of its whole move the chip beside may make in one frame for its move to count
// as more than a jump.
const ONE_FRAME_SHARE = 0.5;

/** Runs in the page: the computed `looks` of the element marked `mark`. */
const looksOf = ({ mark, looks }) => {
  const element = globalThis.document.querySelector(`[${mark}]`);
  const style = globalThis.getComputedStyle(element);
  return Object.fromEntries(looks.map((look) => [look, style.getPropertyValue(look)]));
};

/** Runs in the page: the property names of the transitions running on the element marked `mark`. */
const transitionsOn = (mark) => {
  const element = globalThis.document.querySelector(`[${mark}]`);
  return element
    .getAnimations()
    .filter((animation) => animation.transitionProperty !== undefined)
    .map((animation) => animation.transitionProperty);
};

/**
 * Runs in the page while its animation clock stands still. Each frame says whether a chip holding
 * the remove control labeled `removing` is drawn, its opacity and transform, and the left edge of
 * the chip holding the control labeled `beside` (none when `beside` is `null`). Before the click
 * (`ms` null) it notes the animations already running and returns one frame. After the click it
 * moves every animation the click started to each `frameMs` step of its time up to `ms`, reads a
 * frame there, and lets the page draw once between steps, so an ended exit removes its chip.
 */
const readChipSteps = async ({ removing, beside, chip, frameMs, ms }) => {
  const doc = globalThis.document;
  const chipOf = (name) =>
    [...doc.querySelectorAll(`button[aria-label="${name}"]`)]
      .map((button) => button.closest(chip))
      .find((element) => element && element.getBoundingClientRect().width > 0) ?? null;
  const read = (at) => {
    const leaving = chipOf(removing);
    const neighbor = beside === null ? null : chipOf(beside);
    const look = leaving ? globalThis.getComputedStyle(leaving) : null;
    return {
      at,
      drawn: leaving !== null,
      opacity: look ? look.opacity : null,
      transform: look ? look.transform : null,
      besideLeft: neighbor ? neighbor.getBoundingClientRect().left : null
    };
  };
  if (ms === null) {
    globalThis.animationsBeforeClick = new Set(doc.getAnimations());
    return [read(0)];
  }
  const frames = [];
  for (let step = 0; step * frameMs <= ms; step += 1) {
    const at = step * frameMs;
    for (const animation of doc.getAnimations()) {
      if (globalThis.animationsBeforeClick.has(animation)) continue;
      animation.currentTime = Math.min(at, animation.effect.getComputedTiming().endTime);
    }
    frames.push(read(at));
    await new Promise((resolve) => globalThis.requestAnimationFrame(resolve));
  }
  return frames;
};

/** Picks a service and a client in the card's settings menu so both filter chips show. */
const showBothChips = async (page) => {
  for (const group of [0, 1]) {
    await page.locator(GEAR).first().click();
    await page.evaluate(settle);
    await page.locator('.am-dropdown [role="group"]').nth(group).locator('button').nth(1).click();
    await page.evaluate(settle);
    if ((await page.locator('.am-dropdown').count()) > 0) await closeMenu(page);
  }
  await page.waitForTimeout(SETTLE_MS);
};

/**
 * Forces each state of the service chip's remove control through the DevTools protocol, and
 * returns, per state, the eased looks that change and the transitions that start.
 */
const readStates = async (page) => {
  const mark = 'data-chip-remove-check';
  await page.evaluate(
    ({ name, attribute }) =>
      globalThis.document.querySelector(`button[aria-label="${name}"]`).setAttribute(attribute, ''),
    { name: REMOVE_SERVICE, attribute: mark }
  );
  const session = await page.context().newCDPSession(page);
  await session.send('DOM.enable');
  await session.send('CSS.enable');
  await session.send('Animation.enable');
  const { root } = await session.send('DOM.getDocument', { depth: -1 });
  const { nodeId } = await session.send('DOM.querySelector', {
    nodeId: root.nodeId,
    selector: `[${mark}]`
  });
  const force = (forcedPseudoClasses) =>
    session.send('CSS.forcePseudoState', { nodeId, forcedPseudoClasses });
  const states = [];
  for (const { name, from, to } of STATES) {
    await force(from);
    await page.waitForTimeout(SETTLE_MS);
    const before = await page.evaluate(looksOf, { mark, looks: EASED_LOOKS });
    // The animation clock stands still while the new state's transitions are read, so a short
    // one cannot end before the read on a busy machine.
    await session.send('Animation.setPlaybackRate', { playbackRate: 0 });
    await force(to);
    const started = await page.evaluate(transitionsOn, mark);
    await session.send('Animation.setPlaybackRate', { playbackRate: 1 });
    await page.waitForTimeout(SETTLE_MS);
    const after = await page.evaluate(looksOf, { mark, looks: EASED_LOOKS });
    const changed = EASED_LOOKS.filter((look) => before[look] !== after[look]).map((look) => ({
      look,
      from: before[look],
      to: after[look]
    }));
    states.push({ name, changed, started });
  }
  await force([]);
  await session.detach();
  return states;
};

/**
 * Why a removed chip, whose last look before the click was `rest` and whose frames from the click
 * on are `frames`, left with no exit: it was drawn in fewer than two frames after the click, or in
 * none with a look between its rest and gone. `null` when it left through an exit.
 */
const missingExit = (rest, frames) => {
  const drawnFrames = frames.filter(({ drawn }) => drawn);
  const between = drawnFrames.filter(
    ({ opacity, transform }) => opacity !== rest.opacity || transform !== rest.transform
  );
  return drawnFrames.length >= 2 && between.length > 0
    ? null
    : `the removed chip is drawn in ${drawnFrames.length} frame(s) after the click, ${between.length} of them with a look between its rest (opacity ${rest.opacity}, transform ${rest.transform}) and gone, so it leaves with no exit`;
};

/**
 * Clicks the remove control labeled `removing` and returns what `readChipSteps` saw (with the chip
 * holding the control labeled `beside`, or none for `null`): the frame before the click (`rest`)
 * and the frames from the click on (`after`), each at its animation time from the click. The
 * page's animation clock stands still meanwhile (Chrome DevTools `Animation.setPlaybackRate` 0),
 * so the exit cannot run on between the click and the first step.
 */
const removeChip = async (page, removing, beside) => {
  const session = await page.context().newCDPSession(page);
  await session.send('Animation.enable');
  await session.send('Animation.setPlaybackRate', { playbackRate: 0 });
  try {
    const watch = { removing, beside, chip: CHIP, frameMs: FRAME_MS };
    const [rest] = await page.evaluate(readChipSteps, { ...watch, ms: null });
    await page.getByRole('button', { name: removing, exact: true }).click();
    return { rest, after: await page.evaluate(readChipSteps, { ...watch, ms: WATCH_MS }) };
  } finally {
    await session.send('Animation.setPlaybackRate', { playbackRate: 1 });
    await session.detach();
  }
};

test(
  'the Dashboard Downloads filter chips ease their remove control and leave smoothly, and hold still under reduced motion',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const motion of ['no-preference', 'reduce']) {
        const { context, page } = await openDemo(browser, { width: WIDTH });
        try {
          await page.emulateMedia({ reducedMotion: motion });
          assert.ok(
            await showTab(page, 'dashboard', showing(page, CARD)),
            `${motion}: the Dashboard never drew the Downloads card`
          );
          await resize(page, WIDTH);
          await showBothChips(page);
          assert.equal(
            await page.locator(`${CARD} button[aria-label="${REMOVE_SERVICE}"]`).count(),
            1,
            `${motion}: picking a service drew no service filter chip`
          );
          assert.equal(
            await page.locator(`${CARD} button[aria-label="${REMOVE_CLIENT}"]`).count(),
            1,
            `${motion}: picking a client drew no client filter chip`
          );

          for (const { name, changed, started } of await readStates(page)) {
            if (motion === 'no-preference') {
              if (changed.length === 0) {
                wrong.push(`${motion}: the remove control's ${name} changes nothing it can ease`);
              }
              for (const { look, from, to } of changed) {
                if (!started.includes(look)) {
                  wrong.push(
                    `${motion}: the remove control's ${name} snaps its ${look} from ${from} to ${to} with no transition`
                  );
                }
              }
            } else if (started.length > 0) {
              wrong.push(
                `${motion}: the remove control's ${name} still runs transitions on ${started.join(', ')}`
              );
            }
          }

          const { rest, after: frames } = await removeChip(page, REMOVE_SERVICE, REMOVE_CLIENT);
          assert.ok(rest?.drawn, `${motion}: the service chip was not drawn before the click`);
          const drawnFrames = frames.filter(({ drawn }) => drawn);
          const between = drawnFrames.filter(
            ({ opacity, transform }) => opacity !== rest.opacity || transform !== rest.transform
          );
          const lastDrawn = drawnFrames.at(-1);
          if (motion === 'no-preference') {
            const missing = missingExit(rest, frames);
            if (missing !== null) wrong.push(`${motion}: ${missing}`);
            const lefts = [rest, ...frames]
              .map(({ besideLeft }) => besideLeft)
              .filter((left) => left !== null);
            const whole = Math.abs(lefts.at(-1) - lefts[0]);
            const steps = lefts.slice(1).map((left, index) => Math.abs(left - lefts[index]));
            const largest = Math.max(0, ...steps);
            if (whole > 1 && largest > whole * ONE_FRAME_SHARE) {
              wrong.push(
                `${motion}: the chip beside moves ${Math.round(largest * 10) / 10} of its ${Math.round(whole * 10) / 10} px in one frame`
              );
            }
          } else {
            if (between.length > 0) {
              wrong.push(
                `${motion}: the removed chip shows ${between.length} frame(s) between its rest look and gone`
              );
            }
            if (lastDrawn && lastDrawn.at > INSTANT_MS) {
              wrong.push(
                `${motion}: the removed chip is still drawn ${Math.round(lastDrawn.at)} ms after the click`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's filter chips do not move as they should:\n${wrong.join('\n')}`
      );
    })
);

/** One session of `SESSION_GROUP`, from the address its id picks. */
const session = (id) => {
  const at = (minutes) => new Date(Date.now() - minutes * 60000).toISOString();
  return {
    id,
    service: 'steam',
    clientIp: SESSION_ADDRESSES[id % SESSION_ADDRESSES.length],
    startTimeUtc: at(id * 10),
    endTimeUtc: at(id * 10 - 5),
    cacheHitBytes: 1e9,
    cacheMissBytes: 1e9,
    totalBytes: 2e9,
    cacheHitPercent: 50,
    isActive: false,
    gameName: 'Counter-Strike 2',
    steamAppId: 730,
    depotId: 731,
    datasource: 'default',
    averageBytesPerSecond: 1e6,
    isEvicted: false
  };
};

/**
 * A `server` handler for the Downloads page holding only `SESSION_GROUP`: its row in the
 * Downloads list and its sessions when the page asks for them by id.
 */
const sessionGroupRoute = () => {
  const answer = server(adminAnswers);
  const newest = session(1);
  const group = {
    id: SESSION_GROUP,
    startTimeUtc: session(SESSION_IDS.length).startTimeUtc,
    endTimeUtc: newest.endTimeUtc,
    lastStartTimeUtc: newest.startTimeUtc,
    depotId: 731,
    appName: 'Counter-Strike 2',
    steamAppId: 730,
    epicAppId: null,
    battleNetAppId: null,
    riotAppId: null,
    xboxAppId: null,
    service: 'steam',
    datasource: 'default',
    clientIp: SESSION_ADDRESSES[0],
    averageBytesPerSecond: 1e6,
    cacheHitBytes: SESSION_IDS.length * 1e9,
    cacheMissBytes: SESSION_IDS.length * 1e9,
    cacheHitPercent: 50,
    totalBytes: SESSION_IDS.length * 2e9,
    requestCount: SESSION_IDS.length,
    downloadIds: SESSION_IDS,
    clientIps: SESSION_ADDRESSES,
    depotIds: [731],
    isEvicted: false,
    isPartiallyEvicted: false,
    primaryDownload: newest,
    hasRealGameName: true,
    groupType: 'game'
  };
  return async (route) => {
    const url = route.request().url();
    const path = new URL(url).pathname;
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      return route.fulfill({ json: dashboardBatch() });
    }
    if (path === '/api/downloads/retro') {
      return route.fulfill({
        json: {
          items: [group],
          totalItems: 1,
          totalDownloads: SESSION_IDS.length,
          totalPages: 1,
          currentPage: 1,
          pageSize: 50
        }
      });
    }
    if (path === '/api/downloads/by-ids') {
      const { downloadIds } = JSON.parse(route.request().postData());
      return route.fulfill({ json: downloadIds.map(session) });
    }
    return answer(route);
  };
};

/**
 * Runs in the page: clicks the remove control labeled `first`, then `gapMs` later the one labeled
 * `second`, and resolves once both clicks are made.
 */
const clickTwoRemoves = ({ first, second, gapMs }) =>
  new Promise((resolve) => {
    const press = (name) =>
      globalThis.document.querySelector(`button[aria-label="${name}"]`)?.click();
    press(first);
    globalThis.setTimeout(() => {
      press(second);
      resolve();
    }, gapMs);
  });

/** Runs in the page: the labels of the drawn remove controls among `names`. */
const drawnRemoves = (names) =>
  names.filter((name) =>
    [...globalThis.document.querySelectorAll(`button[aria-label="${name}"]`)].some(
      (button) => button.getBoundingClientRect().width > 0
    )
  );

test(
  "removing two of a Downloads group's address filter chips less than 150 ms apart leaves both removed, in either order",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const names = SESSION_ADDRESSES.map(removeAddress);
      for (const order of [names, [...names].reverse()]) {
        const { context, page } = await openTab(browser, {
          width: WIDTH,
          language: 'en',
          stored: { lancache_downloads_view_mode: 'normal' },
          route: sessionGroupRoute(),
          tab: 'downloads',
          shown: `[data-download-group-id="${SESSION_GROUP}"]`
        });
        try {
          await page
            .locator(`[data-download-group-id="${SESSION_GROUP}"] [aria-expanded]`)
            .first()
            .click();
          await page.locator('.msd-trigger').first().waitFor({ state: 'visible' });
          await page.locator('.msd-trigger').first().click();
          await page.evaluate(settle);
          for (const index of [0, 1]) {
            await page.locator('.msd-option').nth(index).click();
            await page.evaluate(settle);
          }
          await closeMenu(page);
          assert.deepEqual(
            await page.evaluate(drawnRemoves, names),
            names,
            'picking both addresses drew a filter chip for each'
          );
          await page.evaluate(clickTwoRemoves, {
            first: order[0],
            second: order[1],
            gapMs: SECOND_CLICK_MS
          });
          await page.waitForTimeout(SETTLE_MS);
          await page.evaluate(settle);
          const back = await page.evaluate(drawnRemoves, names);
          if (back.length > 0) {
            wrong.push(
              `removed ${order.join(' then ')} ${SECOND_CLICK_MS} ms apart, and ${back.join(', ')} came back`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], `a removed address filter returned:\n${wrong.join('\n')}`);
    })
);

test(
  "a new nickname's pre-filled address chip stays drawn and struck through when its x is pressed, and its undo brings it back",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const [address] = PICKED;
      const { context, page } = await openNewNickname(browser, server(pickAnswers()));
      try {
        const detail = page.locator('.split-view-detail');
        await detail.getByRole('button', { name: removeLabel(address), exact: true }).click();
        await page.waitForTimeout(SETTLE_MS);
        await page.evaluate(settle);
        const marked = await page.evaluate(chipLook, { name: undoLabel(address), chip: CHIP });
        assert.ok(marked, `pressing the x of ${address} took its chip away instead of marking it`);
        assert.ok(
          marked.width > 0 && marked.opacity >= MARKED_OPACITY,
          `the marked chip of ${address} is drawn ${marked.width} px wide at opacity ${marked.opacity}, so it cannot be seen`
        );
        assert.ok(
          marked.struck,
          `the marked chip of ${address} is not struck through (${marked.decoration})`
        );
        await detail.getByRole('button', { name: undoLabel(address), exact: true }).click();
        await page.waitForTimeout(SETTLE_MS);
        await page.evaluate(settle);
        const restored = await page.evaluate(chipLook, {
          name: removeLabel(address),
          chip: CHIP
        });
        assert.ok(restored, `the undo of ${address} did not bring its chip back`);
        assert.ok(
          restored.width > 0 && restored.opacity >= MARKED_OPACITY && !restored.struck,
          `after the undo the chip of ${address} is ${restored.width} px wide at opacity ${restored.opacity}, ${restored.struck ? 'still struck through' : 'not struck through'}`
        );
      } finally {
        await context.close();
      }
    })
);

/**
 * Runs in the page: the chip holding the remove control labeled `name`, with its width, its
 * opacity, its label's text decoration and whether that strikes it through; `null` when no drawn
 * chip holds such a control.
 */
const chipLook = ({ name, chip }) => {
  const holder = [...globalThis.document.querySelectorAll(`button[aria-label="${name}"]`)]
    .map((button) => button.closest(chip))
    .find((element) => element && element.getBoundingClientRect().width > 0);
  if (!holder) return null;
  const label = holder.querySelector('.ip-chip__label') ?? holder;
  const decoration = globalThis.getComputedStyle(label).textDecorationLine;
  return {
    width: holder.getBoundingClientRect().width,
    opacity: Number(globalThis.getComputedStyle(holder).opacity),
    decoration,
    struck: decoration.includes('line-through')
  };
};

test(
  "the Downloads page's cache-result chip leaves through an exit when removed",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: WIDTH,
        language: 'en',
        stored: { lancache_downloads_view_mode: 'normal' },
        route: sessionGroupRoute(),
        tab: 'downloads',
        shown: `[data-download-group-id="${SESSION_GROUP}"]`
      });
      try {
        await page
          .locator(`[data-download-group-id="${SESSION_GROUP}"] [aria-expanded]`)
          .first()
          .click();
        const cached = page
          .locator('.session-filter-pills button')
          .filter({ hasText: CACHED_CHOICE });
        await cached.first().waitFor({ state: 'visible' });
        await cached.first().click();
        await page.evaluate(settle);
        await page.waitForTimeout(SETTLE_MS);
        const { rest, after } = await removeChip(page, REMOVE_CACHE_STATUS, null);
        assert.ok(rest?.drawn, `choosing ${CACHED_CHOICE} drew no cache-result chip`);
        const missing = missingExit(rest, after);
        assert.equal(missing, null, `the Downloads page's cache-result chip: ${missing}`);
      } finally {
        await context.close();
      }
    })
);
