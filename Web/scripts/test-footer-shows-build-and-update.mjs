import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { resolveTokens } from './contrast.mjs';
import { answerGet, answers, openTab, waitFor } from './tab-page.mjs';
import { loadApi, server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Checks every footer display row in English and Chinese at 390 and 1440 px, confirms
 * `ApiService.getVersion()` keeps returning the version string, and verifies reconnect updates,
 * failed reconnect reads keeping the old line, and remounting after sign-out starting from the
 * newer answer without waiting for another read.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const REPO_URL = 'https://github.com/regix1/lancache-manager';
const DEV_COMMIT = 'a05e93b1234567890abcdef1234567890abcdef1';
const DEV_NEXT_COMMIT = 'b16f04c9876543210fedcba9876543210fedcba9';
const DEV_THIRD_COMMIT = 'deadbeef1234567890abcdef1234567890abcdef';

const footerCases = [
  {
    name: 'release current',
    response: {
      version: '1.10.7',
      channel: 'latest',
      commit: null,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) => `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })}`,
    links: (t) => [
      {
        text: t('footer.versionNumber', { version: '1.10.7' }),
        href: `${REPO_URL}/releases/tag/v1.10.7`,
        isUpdate: false
      }
    ]
  },
  {
    name: 'release outdated',
    response: {
      version: '1.10.7',
      channel: 'latest',
      commit: null,
      newerVersion: '1.10.8',
      newerCommit: null
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })} · ${t('footer.updateAvailableVersion', { version: '1.10.8' })}`,
    links: (t) => [
      {
        text: t('footer.versionNumber', { version: '1.10.7' }),
        href: `${REPO_URL}/releases/tag/v1.10.7`,
        isUpdate: false
      },
      {
        text: t('footer.updateAvailableVersion', { version: '1.10.8' }),
        href: `${REPO_URL}/releases/tag/v1.10.8`,
        isUpdate: true
      }
    ]
  },
  {
    name: 'dev current',
    response: {
      version: '1.10.7',
      channel: 'dev',
      commit: DEV_COMMIT,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) => `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)}`,
    links: () => [
      {
        text: DEV_COMMIT.slice(0, 7),
        href: `${REPO_URL}/commit/${DEV_COMMIT}`,
        isUpdate: false
      }
    ]
  },
  {
    name: 'dev outdated',
    response: {
      version: '1.10.7',
      channel: 'dev',
      commit: DEV_COMMIT,
      newerVersion: null,
      newerCommit: DEV_THIRD_COMMIT
    },
    text: (t) =>
      `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)} · ${t('footer.updateAvailable')}`,
    links: (t) => [
      {
        text: DEV_COMMIT.slice(0, 7),
        href: `${REPO_URL}/commit/${DEV_COMMIT}`,
        isUpdate: false
      },
      {
        text: t('footer.updateAvailable'),
        href: `${REPO_URL}/compare/${DEV_COMMIT}...main`,
        isUpdate: true
      }
    ]
  },
  {
    name: 'no channel',
    response: {
      version: '1.10.7',
      channel: null,
      commit: null,
      newerVersion: null,
      newerCommit: null
    },
    text: (t) => `${t('footer.name')} ${t('footer.versionNumber', { version: '1.10.7' })}`,
    links: () => []
  },
  {
    name: 'request failed',
    response: null,
    text: (t) => t('footer.name'),
    links: () => []
  }
];

const readFooter = async (page) => {
  const details = await page.evaluate(() => {
    const footer = globalThis.document.querySelector('footer');
    if (!footer) return null;
    const footerRect = footer.getBoundingClientRect();
    const anchors = [...footer.querySelectorAll('a')].map((anchor) => {
      const rects = [...anchor.getClientRects()].map((r) => ({
        left: r.left,
        right: r.right,
        top: r.top,
        bottom: r.bottom
      }));
      return {
        text: (anchor.textContent ?? '').trim(),
        href: anchor.getAttribute('href'),
        rel: anchor.getAttribute('rel'),
        target: anchor.getAttribute('target'),
        color: globalThis.getComputedStyle(anchor).color,
        rects
      };
    });
    const text = (footer.textContent ?? '').replace(/\s+/g, ' ').trim();
    return {
      text,
      scrollWidth: footer.scrollWidth,
      clientWidth: footer.clientWidth,
      footerRight: footerRect.right,
      footerLeft: footerRect.left,
      anchors
    };
  });
  if (!details) return null;
  const tokens = await page.evaluate(resolveTokens, ['--theme-error-text', '--theme-warning-text']);
  return {
    ...details,
    errorColor: tokens['--theme-error-text'],
    warningColor: tokens['--theme-warning-text']
  };
};

const rectsOverlap = (a, b) =>
  a.left < b.right - 0.5 &&
  a.right > b.left + 0.5 &&
  a.top < b.bottom - 0.5 &&
  a.bottom > b.top + 0.5;

for (const item of footerCases) {
  test(
    `footer draws ${item.name} with right links, colors, and no 390 px clipping in en and zh`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        for (const language of ['en', 'zh']) {
          const t = translator(language);
          for (const width of [390, 1440]) {
            const { context, page } = await openTab(browser, {
              width,
              language,
              route: answerGet('/api/version', (route) =>
                item.response === null
                  ? route.fulfill({ status: 503, json: {} })
                  : route.fulfill({ json: item.response })
              ),
              tab: 'users',
              shown: 'footer'
            });
            try {
              await page.evaluate(settle);
              const shown = await readFooter(page);
              assert.ok(shown, `${language} ${width} ${item.name}: footer missing`);
              assert.ok(
                !shown.text.toLowerCase().includes('unknown'),
                `${language} ${width} ${item.name}: footer showed unknown: "${shown.text}"`
              );
              assert.equal(
                shown.text,
                item.text(t),
                `${language} ${width} ${item.name}: wrong footer text`
              );

              const expectedLinks = item.links(t);
              assert.equal(
                shown.anchors.length,
                expectedLinks.length,
                `${language} ${width} ${item.name}: wrong link count`
              );

              for (let i = 0; i < expectedLinks.length; i += 1) {
                const actual = shown.anchors[i];
                const expected = expectedLinks[i];
                assert.equal(
                  actual.text,
                  expected.text,
                  `${language} ${width} ${item.name}: link text`
                );
                assert.equal(
                  actual.href,
                  expected.href,
                  `${language} ${width} ${item.name}: link href`
                );
                assert.equal(actual.target, '_blank');
                assert.equal(actual.rel, 'noopener noreferrer');
                if (expected.isUpdate) {
                  assert.equal(
                    actual.color,
                    shown.warningColor,
                    `${language} ${width} ${item.name}: update link should use warning amber`
                  );
                  assert.notEqual(
                    actual.color,
                    shown.errorColor,
                    `${language} ${width} ${item.name}: update link must not be red`
                  );
                }
                for (const rect of actual.rects) {
                  assert.ok(
                    rect.left >= shown.footerLeft - 0.5 && rect.right <= shown.footerRight + 0.5,
                    `${language} ${width} ${item.name}: link "${actual.text}" clipped outside footer`
                  );
                }
              }

              assert.ok(
                shown.scrollWidth <= shown.clientWidth + 1,
                `${language} ${width} ${item.name}: horizontal overflow ${shown.scrollWidth} > ${shown.clientWidth}`
              );

              for (let i = 0; i < shown.anchors.length; i += 1) {
                for (let j = i + 1; j < shown.anchors.length; j += 1) {
                  for (const rectA of shown.anchors[i].rects) {
                    for (const rectB of shown.anchors[j].rects) {
                      assert.ok(
                        !rectsOverlap(rectA, rectB),
                        `${language} ${width} ${item.name}: links overlap`
                      );
                    }
                  }
                }
              }
            } finally {
              await context.close();
            }
          }
        }
      });
    }
  );
}

test('ApiService.getVersion keeps returning the version string', async () => {
  const originalFetch = globalThis.fetch;
  try {
    const api = await loadApi('footer-version-string');
    globalThis.fetch = async () =>
      new Response(
        JSON.stringify({
          version: '1.10.7',
          channel: 'latest',
          commit: null,
          newerVersion: '1.10.8',
          newerCommit: null
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      );
    assert.equal(await api.getVersion(), '1.10.7');

    globalThis.fetch = async () => new Response(null, { status: 204 });
    assert.equal(await api.getVersion(), '');
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test(
  'footer updates on reconnect without reload, keeps line on failed reread, and seeds remount after sign-out',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      const baseAnswers = answers();
      let signedIn = true;
      let sessionNumber = 1;
      let versionCalls = 0;
      let versionMode = {
        kind: 'ok',
        body: {
          version: '1.10.7',
          channel: 'dev',
          commit: DEV_COMMIT,
          newerVersion: null,
          newerCommit: DEV_THIRD_COMMIT
        }
      };

      const base = server(baseAnswers);
      const route = async (requestRoute) => {
        const req = requestRoute.request();
        const pathname = new URL(req.url()).pathname;
        if (pathname === '/api/version' && req.method() === 'GET') {
          versionCalls += 1;
          if (versionMode.kind === 'fail') {
            return requestRoute.fulfill({ status: 503, json: {} });
          }
          return requestRoute.fulfill({ json: versionMode.body });
        }
        if (pathname === '/api/auth/logout' && req.method() === 'POST') {
          signedIn = false;
          return requestRoute.fulfill({ json: { success: true } });
        }
        if (pathname === '/api/auth/status' && req.method() === 'GET') {
          if (!signedIn) {
            return requestRoute.fulfill({
              json: {
                ...baseAnswers['/api/auth/status'],
                isAuthenticated: false,
                sessionType: null,
                sessionId: null,
                accountId: null,
                isMainAdmin: false
              }
            });
          }
          return requestRoute.fulfill({
            json: {
              ...baseAnswers['/api/auth/status'],
              sessionId:
                sessionNumber === 1
                  ? baseAnswers['/api/auth/status'].sessionId
                  : `session-${sessionNumber}`
            }
          });
        }
        return base(requestRoute);
      };

      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.split-view ul.list-rows--items > li'
      });
      try {
        await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
        await page.evaluate(settle);
        await page.evaluate(() => {
          globalThis.__samePageDocument = 'alive';
        });
        const initial = await readFooter(page);
        assert.equal(
          initial.text,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_COMMIT.slice(0, 7)} · ${t('footer.updateAvailable')}`
        );

        // Reconnect onto a newer dev commit with no update available.
        versionMode = {
          kind: 'ok',
          body: {
            version: '1.10.7',
            channel: 'dev',
            commit: DEV_NEXT_COMMIT,
            newerVersion: null,
            newerCommit: null
          }
        };
        const callsBeforeReconnect = versionCalls;
        hub.drop();
        await page.waitForFunction(
          (expected) =>
            (globalThis.document.querySelector('footer')?.textContent ?? '')
              .replace(/\s+/g, ' ')
              .trim() === expected,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)}`,
          { timeout: 10000 }
        );
        assert.ok(versionCalls > callsBeforeReconnect, 'reconnect should fetch /api/version again');
        assert.equal(
          await page.evaluate(() => globalThis.__samePageDocument),
          'alive',
          'page must not reload'
        );
        const updated = await readFooter(page);
        assert.equal(updated.anchors.length, 1);
        assert.equal(updated.anchors[0].href, `${REPO_URL}/commit/${DEV_NEXT_COMMIT}`);

        // A failed reread on reconnect must keep the new line.
        versionMode = { kind: 'fail' };
        const callsBeforeFail = versionCalls;
        hub.drop();
        await waitFor(
          () => versionCalls > callsBeforeFail,
          'reconnect never sent another /api/version request'
        );
        await page.evaluate(settle);
        const kept = await readFooter(page);
        assert.equal(
          kept.text,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)}`,
          'failed reconnect read must keep the previous footer line'
        );

        // Record the very first footer text drawn when the footer remounts after sign-out and sign-in.
        await page.evaluate(() => {
          globalThis.__firstRemountFooter = null;
          globalThis.__sawFooterRemoved = false;
          const observer = new globalThis.MutationObserver(() => {
            const footer = globalThis.document.querySelector('footer');
            if (!footer) {
              globalThis.__sawFooterRemoved = true;
            } else if (globalThis.__sawFooterRemoved && globalThis.__firstRemountFooter === null) {
              globalThis.__firstRemountFooter = (footer.textContent ?? '')
                .replace(/\s+/g, ' ')
                .trim();
              observer.disconnect();
            }
          });
          observer.observe(globalThis.document.body, { childList: true, subtree: true });
        });

        await page.getByRole('button', { name: 'Log out', exact: true }).click();
        await page.locator('footer').waitFor({ state: 'detached', timeout: 5000 });

        // Sign back in with a new session ID while /api/version stays failing so only cachedVersion can supply the new commit.
        sessionNumber += 1;
        signedIn = true;
        await page.evaluate(() => {
          globalThis.dispatchEvent(new Event('auth-state-changed'));
        });
        await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
        await page.evaluate(settle);

        const firstRemountText = await page.evaluate(() => globalThis.__firstRemountFooter);
        assert.equal(
          firstRemountText,
          `${t('footer.name')} ${t('footer.dev')} · ${DEV_NEXT_COMMIT.slice(0, 7)}`,
          'remounted footer must show the newer build from its first draw'
        );
      } finally {
        await context.close();
      }
    });
  }
);

test('an open page shows the update link once the server finds a newer version', async (t) => {
  t.mock.timers.enable({ apis: ['setInterval'] });
  const build = (newerVersion) => ({
    version: '1.10.7',
    channel: 'latest',
    commit: null,
    newerVersion,
    newerCommit: null
  });
  let answer = build(null);
  let reads = 0;
  const footer = mount('src/components/layout/Footer.tsx', 'Footer', {
    use: () => build(null),
    useSignalR: () => ({ isConnected: true }),
    useTranslation: () => ({ t: (key, values) => [key, values?.version].join(' ') }),
    ApiService: {
      getVersionResponse: async () => {
        reads += 1;
        return answer;
      }
    }
  });
  footer.draw();
  answer = build('1.10.8');
  t.mock.timers.tick(6 * 60 * 60 * 1000);
  await turns(3);
  assert.match(JSON.stringify(footer.draw()), /footer\.updateAvailableVersion 1\.10\.8/);

  footer.unmount();
  const readsAtUnmount = reads;
  t.mock.timers.tick(6 * 60 * 60 * 1000);
  assert.equal(reads, readsAtUnmount, 'a footer that left the page reads nothing more');
});
