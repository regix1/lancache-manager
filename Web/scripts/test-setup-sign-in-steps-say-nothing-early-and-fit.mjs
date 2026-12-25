import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The Epic and Xbox steps of setup. While their first sign-in status read is out they do not say
 * that it failed, and nothing moves when it answers. The line that skips the step stands in the
 * middle of its row and reads whole on a phone.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const SIGNED_OUT = {
  isAuthenticated: false,
  loginInProgress: false,
  canSignIn: true,
  canManage: true,
  canLogout: false,
  canCancel: false,
  canRecover: false,
  gamesDiscovered: 0
};

/** Setup on the sign-in step of `service`, whose status reads `readStatus` answers. */
const openStep = async (browser, { service, width, language, readStatus }) => {
  const t = translator(language);
  const base = answers();
  const statusPath = `/api/${service}/game-mappings/auth-status`;
  const setup = {
    ...base['/api/system/setup'],
    isCompleted: false,
    currentSetupStep: `${service}-auth`,
    dataSourceChoice: service
  };
  const stub = server({
    ...base,
    '/api/system/setup': setup,
    [`/api/${service}/game-mappings/schedule`]: { isProcessing: false, status: 'idle' }
  });
  const route = async (request) => {
    const asked = request.request();
    if (new URL(asked.url()).pathname === statusPath) return readStatus(request);
    return asked.method() === 'PATCH' ? request.fulfill({ json: {} }) : stub(request);
  };
  const label = t(`initialization.${service}Auth.connectButton`);
  const { context, page } = await openTab(browser, {
    width,
    language,
    route,
    tab: 'dashboard',
    shown: `button:has-text("${label}")`
  });
  await page.evaluate(settle);
  return { context, page, t, connect: page.getByRole('button', { name: label, exact: true }) };
};

for (const service of ['epic', 'xbox']) {
  for (const width of [1440, 390]) {
    test(
      `the ${service} step names no failed check before its first read ends, at ${width} px`,
      runsIfPlaywright,
      async () => {
        await withBrowser(async (browser) => {
          for (const ending of ['answers', 'fails']) {
            const read = deferred();
            const { context, page, t, connect } = await openStep(browser, {
              service,
              width,
              language: 'en',
              readStatus: async (request) => {
                await read.promise;
                return ending === 'answers'
                  ? request.fulfill({ json: SIGNED_OUT })
                  : request.fulfill({ status: 500, json: {} });
              }
            });
            try {
              const reason = page.getByText(t('errors.integration.statusUnavailable'));
              assert.equal(await reason.count(), 0, 'the step says the check failed too early');
              assert.equal(await connect.isDisabled(), true);
              const before = await connect.boundingBox();
              read.resolve();
              if (ending === 'answers') {
                await page.waitForFunction(
                  (name) =>
                    [...globalThis.document.querySelectorAll('button')].some(
                      (button) => button.innerText === name && !button.disabled
                    ),
                  t(`initialization.${service}Auth.connectButton`)
                );
                assert.equal(await reason.count(), 0);
                assert.deepEqual(await connect.boundingBox(), before, 'the button moved');
              } else {
                await reason.waitFor({ state: 'visible' });
                assert.equal(await connect.isDisabled(), true);
              }
            } finally {
              await context.close();
            }
          }
        });
      }
    );
  }

  test(`the skip line of the ${service} step is centered and whole`, runsIfPlaywright, async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390, 320]) {
        for (const language of ['en', 'zh']) {
          const { context, page, t } = await openStep(browser, {
            service,
            width,
            language,
            readStatus: (request) => request.fulfill({ json: SIGNED_OUT })
          });
          try {
            const skip = page.getByRole('button', {
              name: t(`initialization.${service}Auth.skipNote`),
              exact: true
            });
            const { text, button, row, lines } = await skip.evaluate((element) => {
              const range = globalThis.document.createRange();
              range.selectNodeContents(element);
              const box = ({ left, right }) => ({ left, right });
              return {
                text: box(range.getBoundingClientRect()),
                button: box(element.getBoundingClientRect()),
                row: box(element.parentElement.getBoundingClientRect()),
                lines: new Set([...range.getClientRects()].map(({ top }) => Math.round(top))).size
              };
            });
            const label = `${width} px, ${language}: ${JSON.stringify({ text, button, row })}`;
            const [before, after] = [text.left - row.left, row.right - text.right];
            assert.ok(
              Math.abs(before - after) <= 1,
              `${before} px left and ${after} px right of the line at ${label}`
            );
            assert.ok(text.left >= button.left && text.right <= button.right, label);
            assert.ok(button.left >= 0 && button.right <= width, label);
            if (width === 1440) assert.equal(lines, 1, label);
            const onTop = await skip.evaluate((element) => {
              const { right, top, height } = element.getBoundingClientRect();
              const hit = globalThis.document.elementFromPoint(right - 2, top + height / 2);
              return hit !== null && element.contains(hit);
            });
            assert.ok(onTop, `${label}: the end of the line is covered`);
          } finally {
            await context.close();
          }
        }
      }
    });
  });
}
