import assert from 'node:assert/strict';
import test from 'node:test';
import { makeFinishedCountRow, REMOVE } from './count-dialog-harness.mjs';
import { makeBaseStub } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) with every API answer faked and one finished
// cache-file count listed, so its card shows in the notification bar. Checks who sees the card's
// Remove button, and that Remove clicked with Management scrolled down leaves the page where it is,
// as a switch from the section nav does.

const countRow = makeFinishedCountRow('count-steam', {
  target: 'Counter-Strike 2',
  targetKind: 'steam',
  targetKey: '730'
});

/** Runs in the page. How far down the page is, and where the header and section nav sit on screen. */
const pagePlace = () => {
  const top = (selector) => {
    const element = globalThis.document.querySelector(selector);
    return element === null ? 'gone' : Math.round(element.getBoundingClientRect().top);
  };
  return {
    scrollY: Math.round(globalThis.scrollY),
    header: top('header'),
    nav: top('.management-nav-container')
  };
};

test(
  'a user-role account sees a finished count card without the Remove button',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const base = makeBaseStub([countRow]);
      const userAnswers = {
        ...base,
        '/api/auth/status': {
          ...base['/api/auth/status'],
          sessionType: 'user',
          isMainAdmin: false,
          accountId: 'account-user'
        }
      };
      for (const tab of ['management', 'dashboard']) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'clients' },
          route: server(userAnswers),
          tab,
          shown: '.notification-card',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const card = page.locator('.notification-card').first();
          assert.ok(await card.isVisible(), `${tab}: the finished count card is shown`);
          assert.equal(
            await card.getByRole('button', { name: REMOVE, exact: true }).count(),
            0,
            `${tab}: a user-role account, which cannot use the Remove dialog, is offered Remove from Cache on a finished count card`
          );
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  'Remove on a finished count card, clicked with Management scrolled down, leaves the page where it is',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // Eighty clients make the Clients section taller than Storage on a phone, so a switch to
      // Storage with nothing holding the page's height cuts the scroll short.
      const answers = {
        ...makeBaseStub([countRow]),
        '/api/client-groups': Array.from({ length: 80 }, (_, index) => ({
          id: index + 1,
          nickname: `Desk ${index + 1}`,
          separateMemberRows: false,
          createdAtUtc: new Date().toISOString(),
          memberIps: [`192.168.2.${index + 1}`]
        }))
      };
      const moved = [];
      let scrolledLegs = 0;
      for (const width of [1440, 390]) {
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'settings' },
          route: server(answers),
          tab: 'management',
          shown: '.management-nav-container',
          fixedClock: true
        });
        try {
          await page.locator('.notification-card').first().waitFor();
          const sections = await page.evaluate(() =>
            [...globalThis.document.querySelectorAll('.management-nav-tab')]
              .filter((tab) => tab.getClientRects().length > 0 && !tab.disabled)
              .map((tab) => tab.id)
              .filter((id) => id !== 'tab-storage')
          );
          assert.ok(sections.length > 0, `${width} wide: no section besides Storage to start from`);
          for (const section of sections) {
            await page.evaluate((id) => globalThis.document.getElementById(id).click(), section);
            await page.evaluate(settle);
            await page.evaluate(() => {
              const target = globalThis.document.scrollingElement;
              target.scrollTop = target.scrollHeight;
            });
            await page.evaluate(settle);
            const before = await page.evaluate(pagePlace);
            // Sent without scrolling the button into view, so the page stays where it was scrolled.
            await page
              .locator('.notification-card')
              .first()
              .getByRole('button', { name: REMOVE, exact: true })
              .dispatchEvent('click');
            await page.evaluate(settle);
            const after = await page.evaluate(pagePlace);
            const shownSection = await page.evaluate(() =>
              globalThis.localStorage.getItem('management-active-section')
            );
            assert.equal(shownSection, 'storage', `${section}: Remove opened Storage`);
            if (before.scrollY > 0) scrolledLegs += 1;
            if (JSON.stringify(after) !== JSON.stringify(before))
              moved.push(
                `${section} at ${width} wide: ${JSON.stringify(before)} became ${JSON.stringify(after)}`
              );
          }
        } finally {
          await context.close();
        }
      }
      assert.ok(
        scrolledLegs > 0,
        'no section could be scrolled down before Remove, so the case is not set up'
      );
      assert.deepEqual(
        moved,
        [],
        'Remove on a finished count card, clicked with Management scrolled down, moved the page'
      );
    });
  }
);
