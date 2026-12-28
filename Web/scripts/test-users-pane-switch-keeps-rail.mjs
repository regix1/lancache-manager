import assert from 'node:assert/strict';
import test from 'node:test';
import {
  answers,
  lateServer,
  listRow,
  openClients,
  openUsers,
  pickRow,
  sharpCornersRow,
  waitFor,
  watchPick
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on the
// Users page, and picks a member's session, Guest access, then the session again, with the
// session's preferences answered 500 ms late. A pick swaps only the detail: the scroller stays
// mounted so its rail never blinks, the new pick opens at its top and fades in over 150 ms,
// nothing outside the detail moves, and a session read once shows its preferences at once, even
// when the read again fails and a save of it fails too. With reduced motion neither the pane nor
// the Management section animates. Runs only with PLAYWRIGHT_PATH set to a playwright-core install
// whose Chromium is downloaded.

const translate = translator('en');
const MEMBER = 'uitest-member';
const MEMBER_SESSION = '9b1d3f5a-7c9e-4b1d-8f3a-5c7e9b1d3f5a';
const MEMBER_PREFERENCES = `/api/user-preferences/session/${MEMBER_SESSION}`;
const VIEWPORT = '.split-view-detail .split-view-detail-scroll > .csb-viewport';
const GUEST_ACCESS = translate('activeSessions.access.title');

/**
 * `answers()` with a member's account signed in once, whose stored preferences turn Sharp corners
 * on, and ten guests so the phone list runs past one screen.
 */
const withMember = () => {
  const stub = answers();
  const [own] = stub['/api/sessions'].sessions;
  const guests = Array.from({ length: 10 }, (_, index) => ({
    ...own,
    id: `4a6c8e0b-2d4f-4a6c-9e0b-${String(index).padStart(12, '0')}`,
    sessionType: 'guest',
    username: null,
    accountId: null,
    isCurrentSession: false,
    ipAddress: `192.168.2.${index + 10}`
  }));
  stub['/api/sessions'] = {
    ...stub['/api/sessions'],
    sessions: [
      own,
      {
        ...own,
        id: MEMBER_SESSION,
        sessionType: 'user',
        username: MEMBER,
        accountId: 'account-member',
        isCurrentSession: false,
        ipAddress: '192.168.1.51'
      },
      ...guests
    ],
    pagination: { totalPages: 1, totalCount: 2 + guests.length, page: 1 }
  };
  stub['/api/accounts'] = [
    ...stub['/api/accounts'],
    {
      ...stub['/api/accounts'][0],
      id: 'account-member',
      username: MEMBER,
      role: 'user',
      isMainAdmin: false
    }
  ];
  stub[MEMBER_PREFERENCES] = { ...stub['/api/user-preferences'], sharpCorners: true };
  return stub;
};

/** Runs in the page. The animation the picked pane's own box runs, from its computed style. */
const paneAnimation = (selector) => {
  const pane = globalThis.document.querySelector(selector)?.firstElementChild;
  const style = pane ? globalThis.getComputedStyle(pane) : null;
  return style ? `${style.animationName} ${style.animationDuration}` : 'no pane';
};

/** The detail's Sharp corners switch, found by its row's translated label. */
const sharpCorners = (page) => sharpCornersRow(page, translate).getByRole('button');

/** The label of the half the switch draws as chosen. */
const chosenHalf = (page) =>
  sharpCorners(page).evaluate((button) =>
    [...button.children]
      .find((half) => !half.classList.contains('text-themed-muted'))
      ?.textContent.trim()
  );

test(
  'picking a session, Guest access and the session again keeps the rail drawn, opens each pick at its top with a 150 ms fade, moves nothing outside the detail, and shows a session read once without loading',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openUsers(browser, {
        width: 1440,
        language: 'en',
        route: lateServer(withMember(), MEMBER_PREFERENCES, { mode: 'late' }),
        fixedClock: true
      });
      try {
        const wrong = [];
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'viewport width');
        await page.evaluate(watchPick);
        await listRow(page, MEMBER).click();
        await waitFor(
          () => page.evaluate(() => globalThis.pickWatch.finished),
          `the samples after ${MEMBER} did not finish`
        );
        const first = await page.evaluate(() => globalThis.pickWatch);
        if (first.loadingFrames === 0) {
          wrong.push('the first pick of the session showed no loading state while it was read');
        }
        await page.evaluate(settle);
        for (const title of [GUEST_ACCESS, MEMBER]) {
          // The pane on screen is scrolled to its end, so the next pick has to bring it back.
          const shown = await page.evaluate((selector) => {
            const viewport = globalThis.document.querySelector(selector);
            const overflows = viewport.scrollHeight > viewport.clientHeight + 1;
            viewport.scrollTop = viewport.scrollHeight;
            return {
              overflows,
              scrollTop: viewport.scrollTop,
              scrollHeight: viewport.scrollHeight,
              clientHeight: viewport.clientHeight
            };
          }, VIEWPORT);
          if (!shown.overflows || shown.scrollTop === 0) {
            wrong.push(
              `the pane before ${title} does not scroll: scrollHeight ${shown.scrollHeight}, ` +
                `clientHeight ${shown.clientHeight}`
            );
          }
          await page.evaluate(watchPick);
          await listRow(page, title).click();
          await waitFor(
            () => page.evaluate(() => globalThis.pickWatch.finished),
            `the samples after ${title} did not finish`
          );
          const watch = await page.evaluate(() => globalThis.pickWatch);
          if (!watch.finished) wrong.push(`the samples after ${title} did not finish`);
          if (watch.railFrames === 0 || watch.railMin <= 0) {
            wrong.push(
              `picking ${title}, the rail's opacity fell to ${watch.railMin} ` +
                `over ${watch.railFrames} frames`
            );
          }
          if (title === MEMBER && watch.loadingFrames > 0) {
            wrong.push(
              `picking the session again showed loading for ${watch.loadingFrames} frames`
            );
          }
          for (const move of watch.moved) wrong.push(`picking ${title} moved ${move}`);
          if (watch.appeared > 0 || watch.disappeared > 0) {
            wrong.push(
              `picking ${title}, ${watch.appeared} elements outside the detail appeared and ` +
                `${watch.disappeared} disappeared`
            );
          }
          await page.evaluate(settle);
          const scrollTop = await page.evaluate(
            (selector) => globalThis.document.querySelector(selector).scrollTop,
            VIEWPORT
          );
          if (scrollTop !== 0) wrong.push(`${title} opened scrolled to ${scrollTop}`);
          const animation = await page.evaluate(paneAnimation, VIEWPORT);
          if (animation !== 'fadeIn 0.15s') {
            wrong.push(`${title} entered with "${animation}", not "fadeIn 0.15s"`);
          }
        }
        assert.deepEqual(
          wrong,
          [],
          'a Users pick blinked the rail, showed loading again, opened below its top, or moved something outside the detail'
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'a session read once, picked again while its read and its save both fail, keeps its stored value under the failed edit',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const reads = { mode: 'late' };
      const answer = lateServer(withMember(), MEMBER_PREFERENCES, reads);
      const { context, page } = await openUsers(browser, {
        width: 1440,
        language: 'en',
        // The server refuses the save and says why.
        route: (route) => {
          const request = route.request();
          return request.method() === 'PATCH' &&
            new URL(request.url()).pathname === `${MEMBER_PREFERENCES}/sharpCorners`
            ? route.fulfill({ status: 500, json: { error: 'save failed' } })
            : answer(route);
        }
      });
      try {
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'viewport width');
        await pickRow(page, translate, MEMBER);
        await sharpCorners(page).waitFor();
        await page.evaluate(settle);
        await pickRow(page, translate, GUEST_ACCESS);
        reads.mode = 'fail';
        await pickRow(page, translate, MEMBER);
        assert.ok(
          await sharpCorners(page).isVisible(),
          'the session picked again shows its preference rows while its read fails'
        );
        assert.equal(
          await chosenHalf(page),
          translate('common.on'),
          'Sharp corners reads as stored'
        );
        await sharpCorners(page).click();
        const detail = page.locator('.split-view-detail');
        await detail.getByRole('button', { name: translate('common.save'), exact: true }).click();
        await detail
          .getByText(translate('activeSessions.errors.savePreferences'), { exact: true })
          .waitFor();
        await page.evaluate(settle);
        // Turned back to the stored value, the row holds no change, so nothing waits for Save.
        await sharpCorners(page).click();
        await page.evaluate(settle);
        assert.equal(
          await chosenHalf(page),
          translate('common.on'),
          'Sharp corners reads On again'
        );
        assert.equal(
          await detail.getByText(translate('user.panes.unsavedChanges'), { exact: true }).count(),
          0,
          'after the failed save the row was put back to the default, not the stored value, so ' +
            'turning it back to the stored value still waits for Save'
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'with reduced motion a Users pick does not fade and the Management section does not rise',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const users = await openUsers(browser, {
        width: 1440,
        language: 'en',
        route: server(withMember())
      });
      try {
        await users.page.emulateMedia({ reducedMotion: 'reduce' });
        await pickRow(users.page, translate, GUEST_ACCESS);
        const animation = await users.page.evaluate(paneAnimation, VIEWPORT);
        if (!animation.startsWith('none ')) {
          wrong.push(`the Users pane entered with "${animation}"`);
        }
      } finally {
        await users.context.close();
      }
      const clients = await openClients(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(answers())
      });
      try {
        await clients.page.emulateMedia({ reducedMotion: 'reduce' });
        const section = await clients.page.evaluate(() => {
          const style = globalThis.getComputedStyle(
            globalThis.document.querySelector('.management-section')
          );
          return style.animationName;
        });
        if (section !== 'none') wrong.push(`the Management section entered with "${section}"`);
      } finally {
        await clients.context.close();
      }
      assert.deepEqual(wrong, [], 'these entrances still animate under reduced motion');
    })
);

test(
  'on a phone a tapped session opens at the page top',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openUsers(browser, {
        width: 390,
        language: 'en',
        route: server(withMember())
      });
      try {
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 390, 'viewport width');
        await page.evaluate(() => globalThis.scrollBy(0, 200));
        const scrolled = await page.evaluate(() => globalThis.scrollY);
        assert.ok(scrolled > 0, 'the phone list scrolls');
        // A DOM click, so the browser does not scroll to the row before the tap lands.
        await listRow(page, MEMBER).evaluate((button) => button.click());
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.scrollY), 0, 'the pick opens at the top');
      } finally {
        await context.close();
      }
    })
);
